import os
import shutil
import socket
import sys
import tempfile
from pathlib import Path
from urllib.parse import urlparse

API_BASE_URL = os.getenv(
    "FILO_API_URL",
    "https://localhost:7038"
).rstrip("/")


def _default_worker_id():
    # Unique per process, so two workers started without FILO_WORKER_ID
    # never share an identity. Production should still set stable names
    # (e.g. ec2-worker-1, ec2-worker-2) so logs and job rows are readable
    # and a restarted worker can clean up its own leftover files.
    host = socket.gethostname().split(".")[0] or "host"
    return f"python-worker-{host}-{os.getpid()}"


WORKER_ID = os.getenv("FILO_WORKER_ID", "").strip() or _default_worker_id()

WORKER_API_KEY = os.getenv(
    "FILO_WORKER_KEY",
    ""
)

DEV_CERT_PATH = os.getenv(
    "FILO_DEV_CERT_PATH",
    str(Path.home() / ".aspnet" / "filo-certs" / "localhost.pem")
)

# Where job files (downloads, FFmpeg output) are written. Media can be
# several GB, so on a server this should be a disk-backed directory: on
# Amazon Linux 2023 the default temp directory (/tmp) is a RAM-backed tmpfs.
# Each worker uses its own subdirectory, named after WORKER_ID.
WORK_DIR = os.getenv("FILO_WORK_DIR", "").strip() or tempfile.gettempdir()

REQUEST_TIMEOUT = 15

MINIMUM_PYTHON = (3, 9)


def worker_work_dir():
    """This worker's private directory for job files."""
    safe_id = "".join(
        c if c.isalnum() or c in "-_." else "_" for c in WORKER_ID
    )
    return Path(WORK_DIR) / f"filo-{safe_id}"


# What each job type needs from the FFmpeg build. FFmpeg packages differ
# (a minimal Linux build may lack libvpx or libmp3lame), and a missing
# encoder otherwise only shows up when a job fails.
REQUIRED_ENCODERS = {
    "libmp3lame": "MP3 conversion and audio grafting",
    "flac": "FLAC conversion",
    "pcm_s16le": "WAV conversion",
    "aac": "MP4/MKV conversion and video grafting",
    "libx264": "MP4/MKV conversion and video grafting",
    "libvpx": "WebM (VP8) conversion",
    "libvpx-vp9": "WebM (VP9) conversion",
    "libopus": "WebM conversion",
}

REQUIRED_FILTERS = {
    "loudnorm": "loudness analysis",
    "concat": "grafting",
    "aresample": "grafting",
}


def _ffmpeg_list(kind):
    import subprocess

    result = subprocess.run(
        ["ffmpeg", "-hide_banner", f"-{kind}"],
        capture_output=True, text=True, timeout=30
    )
    names = set()
    for line in result.stdout.splitlines():
        parts = line.split()
        if len(parts) >= 2:
            names.add(parts[1])
    return names


def missing_ffmpeg_features():
    """Warnings for encoders/filters this FFmpeg build lacks."""
    try:
        encoders = _ffmpeg_list("encoders")
        filters = _ffmpeg_list("filters")
    except Exception as error:
        return [f"Could not list FFmpeg capabilities: {error}"]

    warnings = []
    for name, used_for in REQUIRED_ENCODERS.items():
        if name not in encoders:
            warnings.append(f"FFmpeg has no '{name}' encoder; {used_for} will fail.")
    for name, used_for in REQUIRED_FILTERS.items():
        if name not in filters:
            warnings.append(f"FFmpeg has no '{name}' filter; {used_for} will fail.")
    return warnings


def validate_configuration():
    """
    Checks the configuration before the worker starts.

    Returns (problems, warnings). Problems stop the worker from working
    and must be fixed; warnings are logged but allowed.
    """
    problems = []
    warnings = []

    if sys.version_info < MINIMUM_PYTHON:
        problems.append(
            "Python %d.%d or newer is required (running %d.%d)."
            % (MINIMUM_PYTHON + sys.version_info[:2])
        )

    if not WORKER_API_KEY:
        problems.append(
            "FILO_WORKER_KEY is not set. It must equal the API's "
            "ProcessingWorker:ApiKey."
        )

    parsed = urlparse(API_BASE_URL)

    if parsed.scheme not in ("http", "https") or not parsed.netloc:
        problems.append(
            f"FILO_API_URL must be an http(s) URL, got '{API_BASE_URL}'."
        )
    elif parsed.scheme == "http" and parsed.hostname not in (
        "localhost", "127.0.0.1", "::1"
    ):
        warnings.append(
            "FILO_API_URL uses plain http to a remote host, so the worker "
            "key is sent unencrypted. Use https unless the connection "
            "stays on a private network."
        )

    for tool in ("ffmpeg", "ffprobe"):
        if shutil.which(tool) is None:
            problems.append(f"'{tool}' was not found on PATH.")

    if shutil.which("ffmpeg") is not None:
        warnings.extend(missing_ffmpeg_features())

    work_dir = Path(WORK_DIR)

    if not work_dir.is_dir():
        problems.append(f"FILO_WORK_DIR '{work_dir}' does not exist.")
    elif not os.access(work_dir, os.W_OK):
        problems.append(f"FILO_WORK_DIR '{work_dir}' is not writable.")

    return problems, warnings
