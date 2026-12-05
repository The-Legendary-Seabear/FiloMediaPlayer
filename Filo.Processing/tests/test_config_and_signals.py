"""Configuration validation and stop-signal handling."""

import importlib.util
import signal
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import config
from media_fixtures import HAVE_FFMPEG

_ENTRY = Path(__file__).resolve().parent.parent / "Filo.Processing.py"
_spec = importlib.util.spec_from_file_location("filo_entry", _ENTRY)
entry = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(entry)


class ConfigurationTests(unittest.TestCase):
    def setUp(self):
        self._dir = tempfile.TemporaryDirectory()
        patches = {
            "WORKER_API_KEY": "key",
            "API_BASE_URL": "https://api.example.test",
            "WORK_DIR": self._dir.name,
        }
        self._patches = [mock.patch.object(config, k, v) for k, v in patches.items()]
        for p in self._patches:
            p.start()

    def tearDown(self):
        for p in self._patches:
            p.stop()
        self._dir.cleanup()

    @unittest.skipUnless(HAVE_FFMPEG, "ffmpeg/ffprobe not on PATH")
    def test_valid_configuration(self):
        problems, warnings = config.validate_configuration()
        self.assertEqual([], problems)
        self.assertEqual([], warnings)

    def test_missing_key_and_bad_url_are_problems(self):
        with mock.patch.object(config, "WORKER_API_KEY", ""), \
             mock.patch.object(config, "API_BASE_URL", "api.example.test"):
            problems, _ = config.validate_configuration()
        self.assertTrue(any("FILO_WORKER_KEY" in p for p in problems))
        self.assertTrue(any("FILO_API_URL" in p for p in problems))

    def test_plain_http_to_a_remote_host_is_a_warning(self):
        with mock.patch.object(config, "API_BASE_URL", "http://api.example.test"):
            problems, warnings = config.validate_configuration()
        self.assertFalse(any("FILO_API_URL" in p for p in problems))
        self.assertTrue(any("unencrypted" in w for w in warnings))

    def test_plain_http_to_localhost_is_fine(self):
        with mock.patch.object(config, "API_BASE_URL", "http://127.0.0.1:5000"):
            _, warnings = config.validate_configuration()
        self.assertFalse(any("unencrypted" in w for w in warnings))

    def test_missing_tools_and_work_dir_are_problems(self):
        with mock.patch.object(config.shutil, "which", return_value=None), \
             mock.patch.object(config, "WORK_DIR", str(Path(self._dir.name) / "nope")):
            problems, _ = config.validate_configuration()
        self.assertTrue(any("'ffmpeg' was not found" in p for p in problems))
        self.assertTrue(any("'ffprobe' was not found" in p for p in problems))
        self.assertTrue(any("does not exist" in p for p in problems))

    def test_missing_encoder_is_reported_with_affected_jobs(self):
        with mock.patch.object(config, "_ffmpeg_list",
                               side_effect=lambda kind: {"aac", "flac"} if kind == "encoders"
                               else {"loudnorm", "concat", "aresample"}):
            warnings = config.missing_ffmpeg_features()
        self.assertTrue(any("libvpx-vp9" in w and "WebM (VP9)" in w for w in warnings))
        self.assertTrue(any("libmp3lame" in w for w in warnings))
        self.assertFalse(any("loudnorm" in w for w in warnings))

    def test_default_worker_ids_are_unique_per_process(self):
        with mock.patch.object(config.os, "getpid", return_value=111):
            first = config._default_worker_id()
        with mock.patch.object(config.os, "getpid", return_value=222):
            second = config._default_worker_id()
        self.assertNotEqual(first, second)
        self.assertTrue(first.startswith("python-worker-"))


class StopSignalTests(unittest.TestCase):
    def setUp(self):
        self._saved = {s: signal.getsignal(s) for s in (signal.SIGTERM, signal.SIGINT)}

    def tearDown(self):
        for sig, handler in self._saved.items():
            signal.signal(sig, handler)

    def test_first_signal_requests_graceful_stop_second_interrupts(self):
        worker = mock.Mock(stop_requested=False)
        worker.request_stop.side_effect = lambda: setattr(worker, "stop_requested", True)

        entry.install_signal_handlers(worker)

        signal.raise_signal(signal.SIGTERM)
        worker.request_stop.assert_called_once()

        with self.assertRaises(KeyboardInterrupt):
            signal.raise_signal(signal.SIGTERM)


if __name__ == "__main__":
    unittest.main()
