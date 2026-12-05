"""
Synthetic test media generated with FFmpeg's built-in sources (lavfi), so
the tests never need real user media.
"""

import os
import shutil
import subprocess
from pathlib import Path

HAVE_FFMPEG = shutil.which("ffmpeg") is not None and shutil.which("ffprobe") is not None


def _ffmpeg(*args):
    subprocess.run(
        ["ffmpeg", "-hide_banner", "-nostdin", "-loglevel", "error", "-y", *args],
        check=True,
        timeout=120,
    )


def create_fixtures(folder):
    """Creates the test media in `folder` and returns {name: Path}."""
    folder = Path(folder)
    folder.mkdir(parents=True, exist_ok=True)
    files = {
        "tone_mp3": folder / "tone a.mp3",
        "tone_wav": folder / "tone_b.wav",
        "clip_mp4": folder / "clip.mp4",
        "clip2_mp4": folder / "clip2.mp4",
        "silence_wav": folder / "silence.wav",
        "video_only_mp4": folder / "video_only.mp4",
        "corrupt_mp3": folder / "corrupt.mp3",
    }

    _ffmpeg("-f", "lavfi", "-i", "sine=frequency=440:duration=2:sample_rate=44100",
            "-c:a", "libmp3lame", "-q:a", "4", str(files["tone_mp3"]))
    _ffmpeg("-f", "lavfi", "-i", "sine=frequency=660:duration=1:sample_rate=22050",
            "-ac", "1", str(files["tone_wav"]))
    for name, freq in (("clip_mp4", 440), ("clip2_mp4", 880)):
        _ffmpeg("-f", "lavfi", "-i", "testsrc=size=160x120:rate=15:duration=1",
                "-f", "lavfi", "-i", f"sine=frequency={freq}:duration=1",
                "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest",
                str(files[name]))
    _ffmpeg("-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo", "-t", "2",
            str(files["silence_wav"]))
    _ffmpeg("-f", "lavfi", "-i", "testsrc=size=160x120:rate=15:duration=1",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-an", str(files["video_only_mp4"]))
    files["corrupt_mp3"].write_bytes(os.urandom(4096))

    return files


def probe_streams(path):
    import json
    result = subprocess.run(
        ["ffprobe", "-v", "error", "-show_entries", "stream=codec_type,codec_name",
         "-of", "json", str(path)],
        capture_output=True, text=True, check=True, timeout=60,
    )
    return json.loads(result.stdout).get("streams", [])
