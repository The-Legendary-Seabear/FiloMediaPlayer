"""
Real-FFmpeg tests of conversion, grafting and loudness analysis on
synthetic media. Skipped when ffmpeg/ffprobe are not on PATH.
"""

import math
import tempfile
import unittest
from pathlib import Path

from media_fixtures import HAVE_FFMPEG, create_fixtures, probe_streams

from converter import convert_media
from grafter import graft_media
from normalizer import analyze_loudness, calculate_normalization_gain


@unittest.skipUnless(HAVE_FFMPEG, "ffmpeg/ffprobe not on PATH")
class MediaToolTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls._dir = tempfile.TemporaryDirectory()
        cls.media = create_fixtures(Path(cls._dir.name) / "in")
        cls.out = Path(cls._dir.name) / "out"
        cls.out.mkdir()

    @classmethod
    def tearDownClass(cls):
        cls._dir.cleanup()

    def types(self, path):
        return {(s.get("codec_type"), s.get("codec_name")) for s in probe_streams(path)}

    # ---- conversion: every format/codec the API accepts ----

    def test_conversion_every_supported_format(self):
        cases = [
            ("mp3", None, ("audio", "mp3")),
            ("flac", None, ("audio", "flac")),
            ("wav", None, ("audio", "pcm_s16le")),
            ("mp4", "h264", ("video", "h264")),
            ("webm", "vp8", ("video", "vp8")),
            ("webm", "vp9", ("video", "vp9")),
            ("mkv", None, ("video", "h264")),
        ]
        for fmt, codec, expected in cases:
            with self.subTest(fmt=fmt, codec=codec):
                output = self.out / f"conv_{fmt}_{codec or 'default'}.{fmt}"
                convert_media(str(self.media["clip_mp4"]), str(output), fmt, codec)
                self.assertGreater(output.stat().st_size, 0)
                self.assertIn(expected, self.types(output))

    def test_conversion_of_audio_to_video_format_fails_cleanly(self):
        # No video stream: FFmpeg produces audio only, which the worker's
        # own validation then rejects. Here, conversion itself must not hang.
        output = self.out / "audio_only.mp4"
        try:
            convert_media(str(self.media["tone_mp3"]), str(output), "mp4", "h264")
        except RuntimeError:
            return
        self.assertNotIn("video", {t for t, _ in self.types(output)})

    def test_conversion_rejects_unsupported_format_and_codec(self):
        with self.assertRaises(ValueError):
            convert_media(str(self.media["tone_mp3"]), str(self.out / "x.ogg"), "ogg")
        with self.assertRaises(ValueError):
            convert_media(str(self.media["clip_mp4"]), str(self.out / "x.mp4"), "mp4", "vp9")

    def test_conversion_missing_input(self):
        with self.assertRaises(FileNotFoundError):
            convert_media(str(self.out / "missing.mp3"), str(self.out / "x.flac"), "flac")

    def test_conversion_ffmpeg_failure_reports_stderr(self):
        with self.assertRaises(RuntimeError) as raised:
            convert_media(str(self.media["corrupt_mp3"]), str(self.out / "bad.flac"), "flac")
        self.assertIn("FFmpeg conversion failed", str(raised.exception))

    def test_conversion_timeout_kills_ffmpeg(self):
        with self.assertRaises(RuntimeError) as raised:
            convert_media(str(self.media["clip_mp4"]), str(self.out / "slow.webm"),
                          "webm", "vp9", timeout_seconds=0.01)
        self.assertIn("time limit", str(raised.exception))

    # ---- grafting ----

    def test_audio_graft_joins_mixed_formats(self):
        output = self.out / "grafted.mp3"
        graft_media([self.media["tone_mp3"], self.media["tone_wav"]], output, "audio")
        self.assertIn(("audio", "mp3"), self.types(output))

        duration = float(__import__("subprocess").run(
            ["ffprobe", "-v", "error", "-show_entries", "format=duration",
             "-of", "default=nw=1:nk=1", str(output)],
            capture_output=True, text=True, check=True).stdout)
        self.assertAlmostEqual(duration, 3.0, delta=0.3)  # 2 s + 1 s

    def test_video_graft(self):
        output = self.out / "grafted.mp4"
        graft_media([self.media["clip_mp4"], self.media["clip2_mp4"]], output, "video")
        types = {t for t, _ in self.types(output)}
        self.assertEqual({"audio", "video"}, types)

    def test_graft_requires_two_inputs(self):
        with self.assertRaises(ValueError):
            graft_media([self.media["tone_mp3"]], self.out / "one.mp3", "audio")

    def test_graft_rejects_source_without_audio(self):
        with self.assertRaises(ValueError) as raised:
            graft_media([self.media["clip_mp4"], self.media["video_only_mp4"]],
                        self.out / "noaudio.mp4", "video")
        self.assertIn("no audio stream", str(raised.exception))

    def test_graft_missing_input(self):
        with self.assertRaises(FileNotFoundError):
            graft_media([self.media["tone_mp3"], self.out / "missing.mp3"],
                        self.out / "m.mp3", "audio")

    def test_graft_corrupt_input_fails(self):
        with self.assertRaises(Exception):
            graft_media([self.media["tone_mp3"], self.media["corrupt_mp3"]],
                        self.out / "c.mp3", "audio")

    # ---- loudness ----

    def test_loudness_analysis_gives_a_safe_gain(self):
        measurements = analyze_loudness(str(self.media["tone_mp3"]))
        for key in ("integrated_lufs", "true_peak_dbfs", "loudness_range_lu", "threshold_lufs"):
            self.assertTrue(math.isfinite(measurements[key]), key)

        gain = calculate_normalization_gain(measurements)

        # The API rejects gains that would push the true peak above -1.5 dBTP.
        self.assertLessEqual(gain + measurements["true_peak_dbfs"], -1.5 + 1e-6)

    def test_loudness_of_silence_is_rejected_not_saved(self):
        measurements = analyze_loudness(str(self.media["silence_wav"]))
        with self.assertRaises(ValueError):
            calculate_normalization_gain(measurements)

    def test_loudness_corrupt_input(self):
        with self.assertRaises(RuntimeError):
            analyze_loudness(str(self.media["corrupt_mp3"]))


if __name__ == "__main__":
    unittest.main()
