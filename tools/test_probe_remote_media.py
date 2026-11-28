"""Tests for probe_remote_media.py.

Run: python -m unittest discover -s tools -p "test_*.py" -v
Tests that need sample media generate it with ffmpeg and are skipped if
ffmpeg is not on PATH.
"""

import io
import os
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import probe_remote_media as probe  # noqa: E402

SECRET = "SuperSecretSignature123"
HAVE_FFMPEG = shutil.which("ffmpeg") is not None


def make_handler(path, mode):
    """mode: 'ranges' (correct 206s), 'ignore' (always 200), 'expired' (S3 403)."""

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def do_GET(self):
            if mode == "expired":
                body = (b"<?xml version='1.0'?><Error><Code>AccessDenied</Code>"
                        b"<Message>Request has expired</Message>"
                        b"<X-Amz-Expires>7200</X-Amz-Expires>"
                        b"<RequestId>" + SECRET.encode() + b"</RequestId></Error>")
                self.send_response(403)
                self.send_header("Content-Type", "application/xml")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)
                return

            with open(path, "rb") as f:
                data = f.read()
            size = len(data)
            rng = self.headers.get("Range")

            if mode == "ignore" or not rng:
                self.send_response(200)
                self.send_header("Content-Type", "video/mp4")
                self.send_header("Content-Length", str(size))
                self.end_headers()
                try:
                    self.wfile.write(data)
                except (ConnectionError, OSError):
                    pass
                return

            m = re.fullmatch(r"bytes=(\d*)-(\d*)", rng)
            first, last = m.group(1), m.group(2)
            if first == "":
                start, end = size - int(last), size - 1
            else:
                start = int(first)
                end = int(last) if last else size - 1
            end = min(end, size - 1)
            chunk = data[start:end + 1]
            self.send_response(206)
            self.send_header("Content-Type", "video/mp4")
            self.send_header("Accept-Ranges", "bytes")
            self.send_header("Content-Range", f"bytes {start}-{end}/{size}")
            self.send_header("Content-Length", str(len(chunk)))
            self.end_headers()
            self.wfile.write(chunk)

    return Handler


class Server:
    def __init__(self, path, mode="ranges"):
        self.httpd = ThreadingHTTPServer(("127.0.0.1", 0), make_handler(path, mode))
        self.thread = threading.Thread(target=self.httpd.serve_forever, daemon=True)

    def __enter__(self):
        self.thread.start()
        port = self.httpd.server_address[1]
        # Looks like a presigned URL so redaction is exercised.
        return (f"http://127.0.0.1:{port}/users/7/media/abc.mp4"
                f"?X-Amz-Algorithm=AWS4-HMAC-SHA256&X-Amz-Credential=AKIAEXAMPLE%2F2026"
                f"&X-Amz-Signature={SECRET}")

    def __exit__(self, *exc):
        self.httpd.shutdown()
        self.httpd.server_close()


def run_probe(**kwargs):
    out = io.StringIO()
    code = probe.run(out=out, **kwargs)
    return code, out.getvalue()


@unittest.skipUnless(HAVE_FFMPEG, "ffmpeg not on PATH")
class ProbeWithMediaTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.mkdtemp()
        common = ["ffmpeg", "-v", "error", "-y",
                  "-f", "lavfi", "-i", "testsrc=size=320x240:rate=25:duration=6",
                  "-f", "lavfi", "-i", "sine=frequency=440:duration=6",
                  "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-shortest"]
        cls.faststart = os.path.join(cls.tmp, "faststart.mp4")
        cls.trailing = os.path.join(cls.tmp, "trailing.mp4")
        subprocess.run(common + ["-movflags", "+faststart", cls.faststart], check=True)
        subprocess.run(common + [cls.trailing], check=True)

    @classmethod
    def tearDownClass(cls):
        shutil.rmtree(cls.tmp, ignore_errors=True)

    def test_local_faststart_file(self):
        code, out = run_probe(file=self.faststart)
        self.assertEqual(code, 0, out)
        self.assertIn("moov BEFORE mdat", out)
        self.assertIn("vide: codec=avc1", out)
        self.assertIn("soun: codec=mp4a", out)
        self.assertIn("Interleaving looks normal", out)

    def test_local_trailing_moov_file(self):
        code, out = run_probe(file=self.trailing)
        self.assertEqual(code, 0, out)
        self.assertIn("moov AFTER mdat", out)
        self.assertIn("not fast start", out)

    def test_remote_with_ranges_passes_and_never_prints_url(self):
        with Server(self.faststart) as url:
            code, out = run_probe(url=url, throughput_mb=1)
        self.assertEqual(code, 0, out)
        self.assertNotIn("FAIL", out)
        self.assertIn("moov BEFORE mdat", out)
        self.assertIn("Throughput / required bitrate", out)
        self.assertNotIn(SECRET, out)
        self.assertNotIn("AKIAEXAMPLE", out)
        self.assertNotIn("127.0.0.1", out)
        self.assertNotIn("/users/7/media", out)

    def test_remote_trailing_moov_detected_via_ranges(self):
        with Server(self.trailing) as url:
            code, out = run_probe(url=url, throughput_mb=0)
        self.assertEqual(code, 0, out)
        self.assertIn("moov AFTER mdat", out)

    def test_server_ignoring_ranges_is_reported(self):
        with Server(self.faststart, mode="ignore") as url:
            code, out = run_probe(url=url, throughput_mb=0)
        self.assertEqual(code, 1, out)
        self.assertIn("[FAIL] first byte", out)
        self.assertIn("NOT fully supported", out)
        self.assertNotIn(SECRET, out)


class ProbeErrorTests(unittest.TestCase):
    def test_expired_presigned_url_reports_code_without_secrets(self):
        with tempfile.NamedTemporaryFile(delete=False) as f:
            f.write(b"x" * 100)
        try:
            with Server(f.name, mode="expired") as url:
                code, out = run_probe(url=url, throughput_mb=0)
        finally:
            os.unlink(f.name)
        self.assertEqual(code, 1)
        self.assertIn("HTTP 403", out)
        self.assertIn("AccessDenied", out)
        self.assertIn("Request has expired", out)
        self.assertNotIn(SECRET, out)

    def test_connection_failure_is_redacted(self):
        url = f"http://127.0.0.1:1/x.mp4?X-Amz-Signature={SECRET}"
        code, out = run_probe(url=url, throughput_mb=0, timeout=2)
        self.assertEqual(code, 1)
        self.assertNotIn(SECRET, out)


class InterleaveTests(unittest.TestCase):
    def test_well_interleaved(self):
        # 1 s chunks alternating video/audio, ~100 KB apart.
        video = [(float(i), i * 200_000) for i in range(60)]
        audio = [(float(i), i * 200_000 + 100_000) for i in range(60)]
        il = probe.analyze_interleave(video, audio)
        self.assertLessEqual(il.max_skew_seconds, 1.0)
        self.assertFalse(il.poor)

    def test_audio_stored_after_all_video_is_poor(self):
        video = [(float(i), i * 1_000_000) for i in range(60)]
        audio = [(float(i), 60_000_000 + i * 20_000) for i in range(60)]
        il = probe.analyze_interleave(video, audio)
        self.assertGreater(il.max_skew_seconds, 50)
        self.assertTrue(il.poor)

    def test_missing_track_returns_none(self):
        self.assertIsNone(probe.analyze_interleave([(0.0, 0)], []))


class HelperTests(unittest.TestCase):
    def test_parse_content_range(self):
        self.assertEqual(probe.parse_content_range("bytes 0-0/1234"), (0, 0, 1234))
        self.assertEqual(probe.parse_content_range("bytes 5-9/*"), (5, 9, None))
        self.assertEqual(probe.parse_content_range(None), (None, None, None))
        self.assertEqual(probe.parse_content_range("garbage"), (None, None, None))

    def test_redactor_removes_all_url_forms(self):
        url = f"https://bucket.s3.amazonaws.com/users/1/a.mp4?X-Amz-Signature={SECRET}&X-Amz-Date=20261128"
        r = probe.Redactor(url)
        text = f"failed {url} host bucket.s3.amazonaws.com sig {SECRET} X-Amz-Credential=AKIA123"
        cleaned = r(text)
        self.assertNotIn(SECRET, cleaned)
        self.assertNotIn("bucket.s3.amazonaws.com", cleaned)
        self.assertNotIn("AKIA123", cleaned)

    def test_chunk_start_times_from_stsc_and_stts(self):
        t = probe.Track(timescale=1000, duration_units=4000)
        t.stts = [(4, 1000)]          # 4 samples, 1 s each
        t.stsc = [(1, 2)]             # 2 samples per chunk
        t.chunk_offsets = [100, 200]
        self.assertEqual(t.chunk_start_times(), [0.0, 2.0])


if __name__ == "__main__":
    unittest.main()
