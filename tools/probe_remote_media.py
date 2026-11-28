"""Probe a remote (or local) MP4/MOV file the way a streaming player sees it.

Answers, for one media URL:
  * Does the server honour HTTP byte-range requests (206 + Content-Range)?
  * What Content-Type / size does it report?
  * Is the container "fast start" (moov before mdat) or is the index at the end?
  * Is it fragmented?
  * How well are audio and video interleaved? (how far apart in the file the
    audio and video for the same moment are)
  * Codecs, per-track and average bitrate.
  * Single-connection download throughput from this machine, compared with
    the bitrate the file needs.

Presigned URLs are credentials. This script never prints the URL, its host,
path or query string, and never passes it to another process. Supply it via:
  * an interactive hidden prompt (default), or
  * the FILO_PROBE_URL environment variable, or
  * --url-file PATH (first line of the file).
It deliberately does NOT accept the URL as a command-line argument, which
would leak it into shell history and the process list.

Usage:
  python tools/probe_remote_media.py
  python tools/probe_remote_media.py --file "C:/path/video.mp4"   # layout only
  python tools/probe_remote_media.py --throughput-mb 32

Only the Python standard library is used.
"""

from __future__ import annotations

import argparse
import bisect
import getpass
import os
import re
import statistics
import struct
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass, field

USER_AGENT = "FiloMediaProbe/1.0"
CONTAINER_BOXES = {b"moov", b"trak", b"mdia", b"minf", b"stbl", b"edts", b"mvex"}

# Above these, a player reading the file front to back has to keep two
# download positions (or seek back and forth) to get audio and video for
# the same moment.
POOR_INTERLEAVE_SKEW_SECONDS = 2.0
POOR_INTERLEAVE_DISTANCE_BYTES = 8 * 1024 * 1024


class ProbeError(Exception):
    pass


# ---------------------------------------------------------------- redaction

class Redactor:
    """Removes every form of the secret URL from text before it is printed."""

    def __init__(self, url: str | None):
        self._secrets: list[str] = []

        if not url:
            return

        parts = urllib.parse.urlsplit(url)
        candidates = [
            url,
            urllib.parse.unquote(url),
            urllib.parse.quote(url, safe=""),
            parts.query,
            urllib.parse.unquote(parts.query),
            parts.netloc,
            parts.path,
        ]
        for _, value in urllib.parse.parse_qsl(parts.query):
            candidates.append(value)

        # Longest first so a substring never leaves part of a longer secret.
        self._secrets = sorted(
            {c for c in candidates if c and len(c) >= 4}, key=len, reverse=True
        )

    def __call__(self, text: object) -> str:
        text = str(text)
        for secret in self._secrets:
            text = text.replace(secret, "<redacted>")
        # Belt and braces: any AWS signing parameter that slipped through.
        text = re.sub(r"(X-Amz-[A-Za-z-]+=)[^&\s\"'<>]+", r"\1<redacted>", text)
        return text


# ------------------------------------------------------------------ readers

@dataclass
class RangeResponse:
    status: int
    headers: dict
    body: bytes


class FileReader:
    def __init__(self, path: str):
        self.path = path
        self.size = os.path.getsize(path)
        self.requests = 0

    def read(self, offset: int, length: int) -> bytes:
        self.requests += 1
        with open(self.path, "rb") as f:
            f.seek(offset)
            return f.read(length)


class HttpRangeReader:
    def __init__(self, url: str, timeout: float, redact: Redactor):
        self._url = url
        self._timeout = timeout
        self._redact = redact
        self.size: int | None = None
        self.requests = 0
        self.bytes_received = 0

    def request(self, range_value: str, max_body: int) -> RangeResponse:
        """Sends one GET with a Range header. Never reads more than max_body
        bytes, so a server that ignores Range cannot make us download the
        whole file."""
        self.requests += 1
        req = urllib.request.Request(
            self._url,
            headers={"Range": f"bytes={range_value}", "User-Agent": USER_AGENT},
            method="GET",
        )
        try:
            with urllib.request.urlopen(req, timeout=self._timeout) as resp:
                body = resp.read(max_body)
                self.bytes_received += len(body)
                return RangeResponse(resp.status, _lower_headers(resp.headers), body)
        except urllib.error.HTTPError as e:
            # Only the S3 error code/message are kept; the body may echo
            # signing details.
            try:
                body = e.read(64 * 1024) if e.fp else b""
            finally:
                e.close()
            raise ProbeError(
                f"HTTP {e.code} for range {range_value}: {describe_s3_error(body, self._redact)}"
            ) from None
        except urllib.error.URLError as e:
            raise ProbeError(f"connection failed: {self._redact(e.reason)}") from None

    def read(self, offset: int, length: int) -> bytes:
        if length <= 0:
            return b""
        end = offset + length - 1
        if self.size is not None:
            end = min(end, self.size - 1)
        resp = self.request(f"{offset}-{end}", end - offset + 1)
        if resp.status != 206:
            raise ProbeError(
                f"server answered a range request with HTTP {resp.status} instead of 206"
            )
        start, _, _ = parse_content_range(resp.headers.get("content-range"))
        if start != offset:
            raise ProbeError(
                f"server returned bytes starting at {start}, expected {offset}"
            )
        return resp.body


def _lower_headers(headers) -> dict:
    return {k.lower(): v for k, v in headers.items()}


def parse_content_range(value: str | None):
    """'bytes 0-0/1234' -> (0, 0, 1234). Total is None for '*'."""
    if not value:
        return None, None, None
    m = re.fullmatch(r"\s*bytes\s+(\d+)-(\d+)/(\d+|\*)\s*", value)
    if not m:
        return None, None, None
    total = None if m.group(3) == "*" else int(m.group(3))
    return int(m.group(1)), int(m.group(2)), total


def describe_s3_error(body: bytes, redact: Redactor) -> str:
    text = body.decode("utf-8", errors="replace")
    code = re.search(r"<Code>([^<]{1,100})</Code>", text)
    message = re.search(r"<Message>([^<]{1,200})</Message>", text)
    parts = []
    if code:
        parts.append(code.group(1))
    if message:
        parts.append(message.group(1))
    return redact(" - ".join(parts)) if parts else "(no S3 error code in response)"


# ------------------------------------------------------- HTTP range checks

@dataclass
class RangeCheck:
    name: str
    ok: bool
    detail: str


@dataclass
class HttpInfo:
    size: int | None = None
    content_type: str | None = None
    accept_ranges: str | None = None
    checks: list[RangeCheck] = field(default_factory=list)

    @property
    def ranges_supported(self) -> bool:
        return bool(self.checks) and all(c.ok for c in self.checks if c.name != "suffix range")


def check_http_ranges(reader: HttpRangeReader) -> HttpInfo:
    info = HttpInfo()

    first = reader.request("0-0", 1)
    info.content_type = first.headers.get("content-type")
    info.accept_ranges = first.headers.get("accept-ranges")
    start, end, total = parse_content_range(first.headers.get("content-range"))

    ok = first.status == 206 and start == 0 and end == 0 and len(first.body) == 1
    info.checks.append(RangeCheck(
        "first byte (bytes=0-0)", ok,
        f"HTTP {first.status}, Content-Range={'present' if start is not None else 'missing'}, "
        f"{len(first.body)} byte(s) read",
    ))

    if first.status != 206 or total is None:
        info.size = _int_or_none(first.headers.get("content-length")) if first.status == 200 else None
        return info

    info.size = total
    reader.size = total

    def exact(name: str, range_value: str, want_start: int, want_len: int):
        try:
            resp = reader.request(range_value, want_len)
            s, e, _ = parse_content_range(resp.headers.get("content-range"))
            good = resp.status == 206 and s == want_start and len(resp.body) == want_len
            info.checks.append(RangeCheck(
                name, good, f"HTTP {resp.status}, start={s}, {len(resp.body)}/{want_len} bytes"))
        except ProbeError as e:
            info.checks.append(RangeCheck(name, False, str(e)))

    n = min(1024, total)
    mid = total // 2
    exact("middle (seek target)", f"{mid}-{mid + n - 1}", mid, min(n, total - mid))
    exact("last bytes (where a trailing moov lives)", f"{total - n}-{total - 1}", total - n, n)
    tail = min(10, total)
    exact("open-ended (bytes=N-)", f"{total - tail}-", total - tail, tail)
    # Informational: players rarely use suffix ranges.
    exact("suffix range", f"-{n}", total - n, n)

    return info


def _int_or_none(v):
    try:
        return int(v)
    except (TypeError, ValueError):
        return None


# --------------------------------------------------------- container layout

@dataclass
class Box:
    type: str
    offset: int
    size: int


def walk_top_level(reader, size: int, max_boxes: int = 500) -> list[Box]:
    boxes: list[Box] = []
    offset = 0
    while offset + 8 <= size and len(boxes) < max_boxes:
        header = reader.read(offset, 16)
        if len(header) < 8:
            break
        box_size, box_type = struct.unpack(">I4s", header[:8])
        if box_size == 1:
            if len(header) < 16:
                break
            box_size = struct.unpack(">Q", header[8:16])[0]
        elif box_size == 0:
            box_size = size - offset
        name = box_type.decode("latin-1")
        if box_size < 8:
            boxes.append(Box(name + " (invalid size)", offset, box_size))
            break
        boxes.append(Box(name, offset, box_size))
        offset += box_size
    return boxes


def iter_children(data: bytes, start: int, end: int):
    pos = start
    while pos + 8 <= end:
        size, kind = struct.unpack(">I4s", data[pos:pos + 8])
        header = 8
        if size == 1:
            size = struct.unpack(">Q", data[pos + 8:pos + 16])[0]
            header = 16
        elif size == 0:
            size = end - pos
        if size < header or pos + size > end:
            return
        yield kind, pos + header, pos + size
        pos += size


@dataclass
class Track:
    handler: str = "?"
    codec: str = "?"
    timescale: int = 0
    duration_units: int = 0
    stts: list = field(default_factory=list)
    stsc: list = field(default_factory=list)
    sample_sizes: list = field(default_factory=list)
    chunk_offsets: list = field(default_factory=list)

    @property
    def duration(self) -> float:
        return self.duration_units / self.timescale if self.timescale else 0.0

    @property
    def total_bytes(self) -> int:
        return sum(self.sample_sizes)

    @property
    def bitrate_mbps(self) -> float:
        return self.total_bytes * 8 / self.duration / 1e6 if self.duration else 0.0

    def chunk_start_times(self) -> list[float]:
        """Start time (seconds) of each chunk, from stsc + stts."""
        if not self.timescale or not self.chunk_offsets:
            return []

        sample_starts = []
        t = 0
        for count, delta in self.stts:
            for _ in range(count):
                sample_starts.append(t)
                t += delta

        times = []
        sample_index = 0
        entries = self.stsc or [(1, 1)]
        for chunk_no in range(1, len(self.chunk_offsets) + 1):
            per_chunk = entries[0][1]
            for first_chunk, samples in entries:
                if first_chunk <= chunk_no:
                    per_chunk = samples
                else:
                    break
            if sample_index < len(sample_starts):
                times.append(sample_starts[sample_index] / self.timescale)
            else:
                times.append(t / self.timescale)
            sample_index += per_chunk
        return times


def parse_moov(data: bytes) -> tuple[list[Track], bool]:
    tracks: list[Track] = []
    has_mvex = False

    def walk(start, end, track: Track | None):
        nonlocal has_mvex
        for kind, body, box_end in iter_children(data, start, end):
            if kind == b"trak":
                t = Track()
                tracks.append(t)
                walk(body, box_end, t)
            elif kind == b"mvex":
                has_mvex = True
            elif kind in CONTAINER_BOXES:
                walk(body, box_end, track)
            elif track is not None:
                parse_leaf(kind, data[body:box_end], track)

    walk(0, len(data), None)
    return tracks, has_mvex


def parse_leaf(kind: bytes, p: bytes, t: Track):
    try:
        if kind == b"mdhd":
            if p[0] == 1:
                t.timescale, t.duration_units = struct.unpack(">IQ", p[20:32])
            else:
                t.timescale, t.duration_units = struct.unpack(">II", p[12:20])
        elif kind == b"hdlr":
            t.handler = p[8:12].decode("latin-1")
        elif kind == b"stsd":
            if struct.unpack(">I", p[4:8])[0] > 0:
                t.codec = p[12:16].decode("latin-1")
        elif kind == b"stts":
            n = struct.unpack(">I", p[4:8])[0]
            t.stts = [struct.unpack(">II", p[8 + 8 * i:16 + 8 * i]) for i in range(n)]
        elif kind == b"stsc":
            n = struct.unpack(">I", p[4:8])[0]
            t.stsc = [struct.unpack(">II", p[8 + 12 * i:16 + 12 * i]) for i in range(n)]
        elif kind == b"stsz":
            uniform, n = struct.unpack(">II", p[4:12])
            t.sample_sizes = (
                [uniform] * n if uniform else list(struct.unpack(f">{n}I", p[12:12 + 4 * n]))
            )
        elif kind == b"stco":
            n = struct.unpack(">I", p[4:8])[0]
            t.chunk_offsets = list(struct.unpack(f">{n}I", p[8:8 + 4 * n]))
        elif kind == b"co64":
            n = struct.unpack(">I", p[4:8])[0]
            t.chunk_offsets = list(struct.unpack(f">{n}Q", p[8:8 + 8 * n]))
    except (struct.error, IndexError):
        pass


@dataclass
class Interleave:
    max_skew_seconds: float
    max_distance_bytes: int
    p95_distance_bytes: int
    median_video_chunk_s: float
    median_audio_chunk_s: float

    @property
    def poor(self) -> bool:
        return (self.max_skew_seconds > POOR_INTERLEAVE_SKEW_SECONDS
                or self.max_distance_bytes > POOR_INTERLEAVE_DISTANCE_BYTES)


def analyze_interleave(video: list[tuple[float, int]],
                       audio: list[tuple[float, int]]) -> Interleave | None:
    """video/audio: [(chunk_start_seconds, file_offset)] in decode order.

    max_skew: reading the file front to back, the largest gap between the
    latest video time and latest audio time seen so far.
    distance: for each video chunk, how far away (bytes) the audio chunk for
    the same moment is stored.
    """
    if not video or not audio:
        return None

    merged = sorted([(o, t, "v") for t, o in video] + [(o, t, "a") for t, o in audio])
    last = {"v": None, "a": None}
    max_skew = 0.0
    for _, t, kind in merged:
        last[kind] = t
        if last["v"] is not None and last["a"] is not None:
            max_skew = max(max_skew, abs(last["v"] - last["a"]))

    audio_times = [t for t, _ in audio]
    distances = []
    for t, offset in video:
        i = max(0, bisect.bisect_right(audio_times, t) - 1)
        distances.append(abs(offset - audio[i][1]))
    distances.sort()
    p95 = distances[min(len(distances) - 1, int(len(distances) * 0.95))]

    def median_chunk(chunks):
        gaps = [b[0] - a[0] for a, b in zip(chunks, chunks[1:])]
        return statistics.median(gaps) if gaps else 0.0

    return Interleave(max_skew, distances[-1], p95, median_chunk(video), median_chunk(audio))


@dataclass
class Layout:
    boxes: list[Box]
    brand: str | None = None
    moov: Box | None = None
    first_mdat: Box | None = None
    fragmented: bool = False
    tracks: list[Track] = field(default_factory=list)
    interleave: Interleave | None = None
    moov_skipped_reason: str | None = None

    @property
    def faststart(self) -> bool | None:
        if not self.moov or not self.first_mdat:
            return None
        return self.moov.offset < self.first_mdat.offset


def inspect_layout(reader, size: int, max_moov_bytes: int) -> Layout:
    layout = Layout(walk_top_level(reader, size))

    for box in layout.boxes:
        if box.type == "ftyp" and layout.brand is None:
            layout.brand = reader.read(box.offset + 8, 4).decode("latin-1")
        elif box.type == "moov" and layout.moov is None:
            layout.moov = box
        elif box.type == "mdat" and layout.first_mdat is None:
            layout.first_mdat = box
        elif box.type in ("moof", "sidx"):
            layout.fragmented = True

    if layout.moov:
        if layout.moov.size > max_moov_bytes:
            layout.moov_skipped_reason = (
                f"moov is {layout.moov.size / 1e6:.1f} MB (> --max-moov-mb)")
        else:
            data = reader.read(layout.moov.offset, layout.moov.size)
            header = 16 if struct.unpack(">I", data[:4])[0] == 1 else 8
            layout.tracks, has_mvex = parse_moov(data[header:])
            layout.fragmented = layout.fragmented or has_mvex

    video = next((t for t in layout.tracks if t.handler == "vide"), None)
    audio = next((t for t in layout.tracks if t.handler == "soun"), None)
    if video and audio:
        layout.interleave = analyze_interleave(
            list(zip(video.chunk_start_times(), video.chunk_offsets)),
            list(zip(audio.chunk_start_times(), audio.chunk_offsets)),
        )
    return layout


# --------------------------------------------------------------- throughput

@dataclass
class Throughput:
    bytes: int
    seconds: float
    ttfb_seconds: float

    @property
    def mbps(self) -> float:
        return self.bytes * 8 / self.seconds / 1e6 if self.seconds > 0 else 0.0


def measure_throughput(url: str, start: int, length: int, timeout: float,
                       redact: Redactor) -> Throughput:
    req = urllib.request.Request(
        url,
        headers={"Range": f"bytes={start}-{start + length - 1}", "User-Agent": USER_AGENT},
    )
    began = time.perf_counter()
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            first = resp.read(1)
            ttfb = time.perf_counter() - began
            received = len(first)
            while received < length:
                block = resp.read(min(256 * 1024, length - received))
                if not block:
                    break
                received += len(block)
    except urllib.error.HTTPError as e:
        raise ProbeError(f"throughput request failed: HTTP {e.code}") from None
    except urllib.error.URLError as e:
        raise ProbeError(f"throughput request failed: {redact(e.reason)}") from None
    return Throughput(received, time.perf_counter() - began, ttfb)


# ------------------------------------------------------------------- report

def mb(n: int | None) -> str:
    return "?" if n is None else f"{n / (1024 * 1024):.2f} MiB"


def run(url: str | None = None, file: str | None = None, *, throughput_mb: float = 16,
        max_moov_mb: float = 64, timeout: float = 30, out=None) -> int:
    out = out or sys.stdout
    redact = Redactor(url)

    def say(line: str = ""):
        print(redact(line), file=out)

    findings: list[str] = []

    try:
        if file:
            reader = FileReader(file)
            size = reader.size
            say(f"Source: local file ({mb(size)})")
            http = None
        else:
            scheme = urllib.parse.urlsplit(url).scheme.lower()
            if scheme not in ("http", "https"):
                say("ERROR: the URL must be http(s).")
                return 2
            say(f"Source: remote {scheme} URL (URL withheld from output)")
            reader = HttpRangeReader(url, timeout, redact)

            say("\n== HTTP byte-range support ==")
            http = check_http_ranges(reader)
            say(f"Content-Type:  {http.content_type}")
            say(f"Accept-Ranges: {http.accept_ranges}")
            say(f"Size:          {mb(http.size)}" + (f" ({http.size} bytes)" if http.size else ""))
            for c in http.checks:
                say(f"  [{'PASS' if c.ok else 'FAIL'}] {c.name}: {c.detail}")

            if not http.ranges_supported:
                findings.append(
                    "Byte ranges are NOT fully supported. Seeking and a trailing "
                    "moov will force the player to re-download from the start.")
            ctype = (http.content_type or "").lower()
            if not (ctype.startswith("video/") or ctype.startswith("audio/")):
                findings.append(
                    f"Content-Type is '{http.content_type}', not video/* or audio/*. "
                    "Media Foundation usually sniffs the content, but this is worth fixing.")

            if not http.ranges_supported or http.size is None:
                say("\nContainer inspection skipped: it needs working byte ranges.")
                print_findings(say, findings)
                return 1
            size = http.size

        say("\n== Container layout ==")
        layout = inspect_layout(reader, size, int(max_moov_mb * 1024 * 1024))
        say(f"Brand: {layout.brand!r} "
            f"({'QuickTime MOV' if layout.brand == 'qt  ' else 'ISO MP4 family'})")
        say("Top-level boxes (in file order):")
        for b in layout.boxes[:30]:
            say(f"  {b.type:<6} at {b.offset:>14,}  size {mb(b.size)}")
        if len(layout.boxes) > 30:
            say(f"  ... {len(layout.boxes) - 30} more")

        if layout.faststart is True:
            say(f"moov BEFORE mdat: fast start (moov at {layout.moov.offset:,}).")
        elif layout.faststart is False:
            say(f"moov AFTER mdat: index at the END of the file "
                f"(moov at {layout.moov.offset:,} of {size:,}).")
            findings.append(
                "moov is at the end of the file (not fast start). The player must "
                "fetch the end of the file before it can start, then seek back.")
        elif layout.fragmented:
            say("Fragmented MP4 (moof boxes); per-fragment indexes.")
        else:
            say("Could not find both moov and mdat.")
            findings.append("Container layout could not be determined.")

        if layout.fragmented:
            say("Fragmented: yes")
        if layout.moov_skipped_reason:
            say(f"Track tables not inspected: {layout.moov_skipped_reason}")

        if layout.tracks:
            say("\n== Tracks ==")
            for t in layout.tracks:
                say(f"  {t.handler}: codec={t.codec} duration={t.duration:.1f}s "
                    f"samples={len(t.sample_sizes)} chunks={len(t.chunk_offsets)} "
                    f"bitrate={t.bitrate_mbps:.2f} Mbps")
                if t.handler == "vide" and t.codec in ("hvc1", "hev1"):
                    findings.append(
                        "Video is HEVC/H.265. Windows needs the HEVC Video Extensions "
                        "to decode it; testers without them cannot play this file.")

        durations = [t.duration for t in layout.tracks if t.duration]
        avg_mbps = size * 8 / max(durations) / 1e6 if durations else None
        if avg_mbps:
            say(f"\nAverage file bitrate: {avg_mbps:.2f} Mbps over {max(durations):.1f}s")
            if avg_mbps > 20:
                findings.append(
                    f"Average bitrate is {avg_mbps:.1f} Mbps. Every viewer needs a "
                    "sustained connection faster than that, plus headroom.")

        if layout.interleave:
            il = layout.interleave
            say("\n== Audio/video interleaving ==")
            say(f"Max A/V skew reading front to back: {il.max_skew_seconds:.2f}s")
            say(f"Max byte distance video->audio for the same moment: {mb(il.max_distance_bytes)}")
            say(f"95th percentile distance: {mb(il.p95_distance_bytes)}")
            say(f"Median chunk duration: video {il.median_video_chunk_s:.2f}s, "
                f"audio {il.median_audio_chunk_s:.2f}s")
            if il.poor:
                findings.append(
                    f"Audio and video are poorly interleaved (skew {il.max_skew_seconds:.1f}s, "
                    f"distance {mb(il.max_distance_bytes)}). A sequential HTTP reader has to "
                    "jump around the file or hold two download positions.")
            else:
                say("Interleaving looks normal for streaming.")

        if not file and throughput_mb > 0:
            say("\n== Single-connection throughput (this machine, right now) ==")
            start = layout.first_mdat.offset if layout.first_mdat else 0
            length = int(min(throughput_mb * 1024 * 1024, size - start))
            tp = measure_throughput(url, start, length, timeout, redact)
            say(f"Downloaded {mb(tp.bytes)} in {tp.seconds:.2f}s "
                f"(time to first byte {tp.ttfb_seconds * 1000:.0f} ms): {tp.mbps:.1f} Mbps")
            if avg_mbps:
                ratio = tp.mbps / avg_mbps
                say(f"Throughput / required bitrate: {ratio:.2f}x")
                if ratio < 1.5:
                    findings.append(
                        f"Measured throughput ({tp.mbps:.1f} Mbps) is less than 1.5x the "
                        f"file's average bitrate ({avg_mbps:.1f} Mbps). Stalls are expected "
                        "on this connection regardless of player.")

        if isinstance(reader, HttpRangeReader):
            say(f"\nRange requests made: {reader.requests}, "
                f"bytes received (excluding throughput test): {mb(reader.bytes_received)}")

        print_findings(say, findings)
        return 0

    except ProbeError as e:
        say(f"\nERROR: {e}")
        return 1
    except Exception as e:  # never let a traceback print the URL
        say(f"\nERROR: unexpected {type(e).__name__}: {e}")
        return 1


def print_findings(say, findings: list[str]):
    say("\n== Findings ==")
    if not findings:
        say("No streaming problems detected in this file or its HTTP delivery.")
    for f in findings:
        say(f"- {f}")


def read_url(args) -> str | None:
    if args.url_file:
        with open(args.url_file, encoding="utf-8") as f:
            return f.readline().strip()
    env = os.environ.get("FILO_PROBE_URL", "").strip()
    if env:
        return env
    return getpass.getpass("Paste the media URL (input is hidden): ").strip()


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--file", help="inspect a local file instead of a URL")
    parser.add_argument("--url-file", help="read the URL from the first line of this file")
    parser.add_argument("--throughput-mb", type=float, default=16,
                        help="MiB to download for the throughput test (0 to skip)")
    parser.add_argument("--max-moov-mb", type=float, default=64)
    parser.add_argument("--timeout", type=float, default=30)
    args = parser.parse_args(argv)

    url = None if args.file else read_url(args)
    if not args.file and not url:
        print("No URL supplied.", file=sys.stderr)
        return 2

    return run(url, args.file, throughput_mb=args.throughput_mb,
               max_moov_mb=args.max_moov_mb, timeout=args.timeout)


if __name__ == "__main__":
    sys.exit(main())
