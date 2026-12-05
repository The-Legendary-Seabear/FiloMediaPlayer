"""
Runs the real worker against a local fake of the Filo API and S3
(fake_filo.py), with real FFmpeg. Covers each job type end to end, failure
reporting, temporary-file cleanup, lost job ownership, graceful shutdown,
two concurrent worker processes, and a hard-killed worker.
"""

import os
import signal
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path

import requests

from fake_filo import WORKER_KEY, FakeFilo
from media_fixtures import HAVE_FFMPEG, create_fixtures, probe_streams

import api_client
import config
import worker as worker_module
from worker import ProcessingWorker

WORKER_SCRIPT = Path(__file__).resolve().parent.parent / "Filo.Processing.py"


def configure(url, worker_id, work_dir, key=WORKER_KEY):
    """Points the (module-level) worker configuration at a test setup."""
    api_client.API_BASE_URL = url
    api_client.WORKER_API_KEY = key
    api_client.WORKER_ID = worker_id
    worker_module.WORKER_ID = worker_id
    config.WORKER_ID = worker_id
    config.WORK_DIR = str(work_dir)


def wait_until(condition, timeout=60, interval=0.1):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if condition():
            return True
        time.sleep(interval)
    return False


@unittest.skipUnless(HAVE_FFMPEG, "ffmpeg/ffprobe not on PATH")
class WorkerProtocolTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls._media_dir = tempfile.TemporaryDirectory()
        cls.media = create_fixtures(cls._media_dir.name)

    @classmethod
    def tearDownClass(cls):
        cls._media_dir.cleanup()

    def setUp(self):
        self.fake = FakeFilo().start()
        self._work = tempfile.TemporaryDirectory()
        self.work_root = Path(self._work.name)
        self._saved_heartbeat = worker_module.HEARTBEAT_INTERVAL
        configure(self.fake.url, "test-worker", self.work_root)
        self.worker = ProcessingWorker()

    def tearDown(self):
        self.worker.close()
        worker_module.HEARTBEAT_INTERVAL = self._saved_heartbeat
        self.fake.stop()
        self._work.cleanup()

    # ---- helpers ----

    def add(self, name, content_type):
        path = self.media[name]
        return self.fake.add_media(path.read_bytes(), path.name, content_type)

    def assert_work_dir_empty(self):
        self.assertEqual([], list(self.worker.work_dir.iterdir()),
                         "temporary job files were left behind")

    def output_streams(self, job):
        media = self.fake.media[job["outputMediaId"]]
        path = self.work_root / ("check_" + media["fileName"])
        path.write_bytes(self.fake.s3[media["key"]])
        return {(s["codec_type"], s.get("codec_name")) for s in probe_streams(path)}

    def routes(self):
        return [route for route, _, _ in self.fake.calls]

    # ---- successful jobs (scenarios 1-4, 10) ----

    def test_audio_graft_job_completes_and_registers_output(self):
        a = self.add("tone_mp3", "audio/mpeg")
        b = self.add("tone_wav", "audio/wav")
        job_id = self.fake.add_job("MediaGrafting",
                                   {"Title": "Joined", "MediaType": "audio", "MediaFileIds": [a, b]})

        self.assertTrue(self.worker.run_once())

        job = self.fake.job(job_id)
        self.assertEqual("Completed", job["status"], job["error"])
        self.assertIn(("audio", "mp3"), self.output_streams(job))
        key = self.fake.media[job["outputMediaId"]]["key"]
        self.assertEqual("processed/1/%d/grafted.mp3" % job_id, key)
        self.assertEqual("audio/mpeg", self.fake.s3_put_types[key])
        self.assert_work_dir_empty()

    def test_video_graft_job(self):
        a = self.add("clip_mp4", "video/mp4")
        b = self.add("clip2_mp4", "video/mp4")
        job_id = self.fake.add_job("MediaGrafting",
                                   {"Title": "Joined", "MediaType": "video", "MediaFileIds": [a, b]})

        self.worker.run_once()

        job = self.fake.job(job_id)
        self.assertEqual("Completed", job["status"], job["error"])
        self.assertEqual({"audio", "video"}, {t for t, _ in self.output_streams(job)})
        self.assert_work_dir_empty()

    def test_conversion_jobs_complete(self):
        source = self.add("clip_mp4", "video/mp4")
        for fmt, codec, expected in (("mp3", None, ("audio", "mp3")),
                                     ("webm", "vp9", ("video", "vp9")),
                                     ("mkv", None, ("video", "h264"))):
            with self.subTest(fmt=fmt):
                job_id = self.fake.add_job("Conversion",
                                           {"TargetFormat": fmt.upper(), "VideoCodec": codec}, source)
                self.worker.run_once()
                job = self.fake.job(job_id)
                self.assertEqual("Completed", job["status"], job["error"])
                self.assertIn(expected, self.output_streams(job))
        self.assert_work_dir_empty()

    def test_loudness_job_saves_safe_gain(self):
        media_id = self.add("tone_mp3", "audio/mpeg")
        job_id = self.fake.add_job("LoudnessAnalysis", {}, media_id)

        self.worker.run_once()

        job = self.fake.job(job_id)
        self.assertEqual("Completed", job["status"], job["error"])
        saved = self.fake.media[media_id]["loudness"]
        self.assertLessEqual(saved["normalizationGainDb"] + saved["truePeakDbfs"], -1.5 + 1e-6)
        # The result call completes the job; no separate /complete call.
        self.assertNotIn("complete", self.routes())
        self.assert_work_dir_empty()

    # ---- failures are reported with actionable messages (5-7, 10) ----

    def assert_failed(self, job_id, *fragments):
        job = self.fake.job(job_id)
        self.assertEqual("Failed", job["status"])
        for fragment in fragments:
            self.assertIn(fragment, job["error"] or "")
        self.assert_work_dir_empty()

    def test_ffmpeg_failure_is_reported(self):
        media_id = self.add("corrupt_mp3", "audio/mpeg")
        job_id = self.fake.add_job("Conversion", {"TargetFormat": "flac"}, media_id)
        self.worker.run_once()
        self.assert_failed(job_id, "FFmpeg conversion failed")

    def test_silent_audio_loudness_fails_instead_of_saving_nonsense(self):
        media_id = self.add("silence_wav", "audio/wav")
        job_id = self.fake.add_job("LoudnessAnalysis", {}, media_id)
        self.worker.run_once()
        self.assert_failed(job_id, "Invalid integrated loudness")
        self.assertNotIn("loudness", self.fake.media[media_id])

    def test_missing_graft_source_is_reported(self):
        a = self.add("tone_mp3", "audio/mpeg")
        job_id = self.fake.add_job("MediaGrafting",
                                   {"Title": "x", "MediaType": "audio", "MediaFileIds": [a, 999]})
        self.worker.run_once()
        self.assert_failed(job_id, "409", "One or more source files are missing")

    def test_graft_source_without_audio_is_reported(self):
        a = self.add("clip_mp4", "video/mp4")
        b = self.add("video_only_mp4", "video/mp4")
        job_id = self.fake.add_job("MediaGrafting",
                                   {"Title": "x", "MediaType": "video", "MediaFileIds": [a, b]})
        self.worker.run_once()
        self.assert_failed(job_id, "no audio stream")

    def test_s3_download_failure_is_reported(self):
        media_id = self.add("tone_mp3", "audio/mpeg")
        del self.fake.s3[self.fake.media[media_id]["key"]]
        job_id = self.fake.add_job("LoudnessAnalysis", {}, media_id)
        self.worker.run_once()
        self.assert_failed(job_id, "403")

    def test_s3_upload_failure_is_reported_and_nothing_registered(self):
        media_id = self.add("tone_mp3", "audio/mpeg")
        job_id = self.fake.add_job("Conversion", {"TargetFormat": "wav"}, media_id)
        self.fake.fail_routes["s3-put"] = 500
        self.worker.run_once()
        self.assert_failed(job_id, "S3 upload failed with HTTP 500")
        self.assertIsNone(self.fake.job(job_id)["outputMediaId"])

    def test_api_failure_on_finalize_is_reported(self):
        media_id = self.add("tone_mp3", "audio/mpeg")
        job_id = self.fake.add_job("Conversion", {"TargetFormat": "wav"}, media_id)
        self.fake.fail_routes["finalize-output"] = 500
        self.worker.run_once()
        self.assert_failed(job_id, "500")

    def test_unknown_job_type_is_reported(self):
        job_id = self.fake.add_job("Transcribe", {})
        self.worker.run_once()
        self.assert_failed(job_id, "Unsupported processing job type")

    def test_empty_queue(self):
        self.assertFalse(self.worker.run_once())

    def test_rejected_worker_key_surfaces_401(self):
        configure(self.fake.url, "test-worker", self.work_root, key="wrong")
        bad = ProcessingWorker()
        try:
            with self.assertRaises(requests.HTTPError) as raised:
                bad.run_once()
            self.assertEqual(401, raised.exception.response.status_code)
        finally:
            bad.close()

    def test_api_unreachable_raises_for_the_poll_loop(self):
        configure("http://127.0.0.1:9", "test-worker", self.work_root)
        with self.assertRaises(requests.ConnectionError):
            self.worker.run_once()

    # ---- ownership, shutdown, cleanup (9, 10) ----

    def test_lost_ownership_stops_before_upload(self):
        worker_module.HEARTBEAT_INTERVAL = 0.1
        media_id = self.add("tone_mp3", "audio/mpeg")
        self.fake.slow_downloads[self.fake.media[media_id]["key"]] = 1.0
        self.fake.heartbeat_status = 409  # e.g. the job was reclaimed
        job_id = self.fake.add_job("Conversion", {"TargetFormat": "wav"}, media_id)

        self.worker.run_once()

        routes = self.routes()
        self.assertNotIn("output-upload", routes)
        self.assertNotIn("finalize-output", routes)
        self.assertNotIn("fail", routes)
        self.assertEqual("Processing", self.fake.job(job_id)["status"])
        self.assert_work_dir_empty()

    def test_transient_heartbeat_errors_do_not_abort_the_job(self):
        worker_module.HEARTBEAT_INTERVAL = 0.1
        media_id = self.add("tone_mp3", "audio/mpeg")
        self.fake.slow_downloads[self.fake.media[media_id]["key"]] = 0.6
        self.fake.heartbeat_status = 503
        job_id = self.fake.add_job("Conversion", {"TargetFormat": "wav"}, media_id)

        self.worker.run_once()

        self.assertEqual("Completed", self.fake.job(job_id)["status"])

    def test_graceful_stop_finishes_current_job_and_claims_no_more(self):
        media_id = self.add("tone_mp3", "audio/mpeg")
        self.fake.slow_downloads[self.fake.media[media_id]["key"]] = 1.0
        first = self.fake.add_job("Conversion", {"TargetFormat": "wav"}, media_id)
        second = self.fake.add_job("Conversion", {"TargetFormat": "flac"}, media_id)

        thread = threading.Thread(target=self.worker.run_forever)
        thread.start()
        self.assertTrue(wait_until(lambda: self.fake.job(first)["status"] == "Processing", 10))
        self.worker.request_stop()
        thread.join(30)

        self.assertFalse(thread.is_alive())
        self.assertEqual("Completed", self.fake.job(first)["status"])
        self.assertEqual("Queued", self.fake.job(second)["status"])

    def test_idle_worker_stops_promptly(self):
        thread = threading.Thread(target=self.worker.run_forever)
        thread.start()
        time.sleep(0.3)
        started = time.monotonic()
        self.worker.request_stop()
        thread.join(5)
        self.assertFalse(thread.is_alive())
        self.assertLess(time.monotonic() - started, 2)

    def test_startup_removes_files_left_by_a_crashed_run(self):
        leftover = self.worker.work_dir / "job-41-abc"
        leftover.mkdir()
        (leftover / "input.mp4").write_bytes(b"partial download")

        again = ProcessingWorker()
        again.close()

        self.assertFalse(leftover.exists())

    def test_workers_use_separate_directories(self):
        configure(self.fake.url, "other-worker", self.work_root)
        other = ProcessingWorker()
        other.close()
        self.assertNotEqual(self.worker.work_dir, other.work_dir)


@unittest.skipUnless(HAVE_FFMPEG, "ffmpeg/ffprobe not on PATH")
class WorkerProcessTests(unittest.TestCase):
    """The real entry point, run as separate OS processes."""

    @classmethod
    def setUpClass(cls):
        cls._media_dir = tempfile.TemporaryDirectory()
        cls.media = create_fixtures(cls._media_dir.name)

    @classmethod
    def tearDownClass(cls):
        cls._media_dir.cleanup()

    def setUp(self):
        self.fake = FakeFilo().start()
        self._work = tempfile.TemporaryDirectory()
        self.work_root = Path(self._work.name)
        self.processes = []

    def tearDown(self):
        for process in self.processes:
            if process.poll() is None:
                process.kill()
            process.wait(10)
        self.fake.stop()
        self._work.cleanup()

    def start_worker(self, worker_id, *args):
        env = dict(os.environ,
                   FILO_API_URL=self.fake.url,
                   FILO_WORKER_KEY=WORKER_KEY,
                   FILO_WORKER_ID=worker_id,
                   FILO_WORK_DIR=str(self.work_root),
                   PYTHONUNBUFFERED="1")
        flags = subprocess.CREATE_NEW_PROCESS_GROUP if os.name == "nt" else 0
        process = subprocess.Popen(
            [sys.executable, str(WORKER_SCRIPT), *(args or ("--run",))],
            cwd=WORKER_SCRIPT.parent, env=env,
            stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, text=True,
            creationflags=flags)
        self.processes.append(process)
        return process

    def stop_gracefully(self, process):
        if os.name == "nt":
            process.send_signal(signal.CTRL_BREAK_EVENT)
        else:
            process.send_signal(signal.SIGTERM)
        return process.wait(60)

    # Scenario 8.
    def test_two_worker_processes_share_the_queue(self):
        a = self.fake.add_media(self.media["tone_mp3"].read_bytes(), "a.mp3", "audio/mpeg")
        b = self.fake.add_media(self.media["tone_wav"].read_bytes(), "b.wav", "audio/wav")
        for key in (self.fake.media[a]["key"], self.fake.media[b]["key"]):
            self.fake.slow_downloads[key] = 0.3  # make the jobs overlap
        jobs = [self.fake.add_job("MediaGrafting",
                                  {"Title": f"G{i}", "MediaType": "audio", "MediaFileIds": [a, b]})
                for i in range(6)]

        w1 = self.start_worker("worker-1")
        w2 = self.start_worker("worker-2")

        done = wait_until(lambda: all(self.fake.job(j)["status"] in ("Completed", "Failed")
                                      for j in jobs), timeout=180)
        self.assertTrue(done, "jobs did not finish")

        claimed_by = {}
        for job_id in jobs:
            job = self.fake.job(job_id)
            self.assertEqual("Completed", job["status"], job["error"])
            self.assertEqual(1, len(job["claims"]), "a job was processed twice")
            claimed_by[job_id] = job["claims"][0]

        self.assertEqual({"worker-1", "worker-2"}, set(claimed_by.values()),
                         "both workers should have taken jobs")

        self.assertEqual(0, self.stop_gracefully(w1), w1.stderr.read())
        self.assertEqual(0, self.stop_gracefully(w2), w2.stderr.read())
        for worker_id in ("worker-1", "worker-2"):
            self.assertEqual([], list((self.work_root / f"filo-{worker_id}").iterdir()))

    # Scenario 9.
    def test_hard_killed_worker_leaves_job_for_recovery_and_cleans_up_on_restart(self):
        media_id = self.fake.add_media(self.media["tone_mp3"].read_bytes(), "a.mp3", "audio/mpeg")
        self.fake.slow_downloads[self.fake.media[media_id]["key"]] = 30
        job_id = self.fake.add_job("Conversion", {"TargetFormat": "wav"}, media_id)

        worker = self.start_worker("worker-k")
        own_dir = self.work_root / "filo-worker-k"
        self.assertTrue(wait_until(
            lambda: self.fake.job(job_id)["status"] == "Processing"
            and own_dir.exists() and any(own_dir.iterdir()), 30))

        worker.kill()  # no chance to clean up or report
        worker.wait(10)

        # The job stays Processing; the API's stale-job recovery reclaims
        # it once heartbeats stop (tested against PostgreSQL in Filo.Api.Tests).
        self.assertEqual("Processing", self.fake.job(job_id)["status"])
        self.assertTrue(any(own_dir.iterdir()), "expected the killed run's files")

        # Restarting the same worker identity removes them.
        restarted = self.start_worker("worker-k", "--once")
        self.assertEqual(0, restarted.wait(60), restarted.stderr.read())
        self.assertEqual([], list(own_dir.iterdir()))

    def test_invalid_configuration_stops_with_clear_error(self):
        env = dict(os.environ, FILO_API_URL=self.fake.url, FILO_WORKER_KEY="",
                   FILO_WORK_DIR=str(self.work_root / "does-not-exist"))
        result = subprocess.run([sys.executable, str(WORKER_SCRIPT), "--run"],
                                cwd=WORKER_SCRIPT.parent, env=env,
                                capture_output=True, text=True, timeout=60)
        self.assertEqual(2, result.returncode)
        self.assertIn("FILO_WORKER_KEY is not set", result.stderr)
        self.assertIn("does not exist", result.stderr)
        self.assertEqual([], self.fake.calls, "no API call before the config is valid")


if __name__ == "__main__":
    unittest.main()
