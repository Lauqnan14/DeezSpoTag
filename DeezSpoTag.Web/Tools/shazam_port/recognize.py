#!/usr/bin/env python3
"""Recognize audio with the modern shazamio_core runtime."""

from __future__ import annotations

import argparse
import asyncio
import json
import os
import shutil
import sys
import tempfile
import time
import uuid
from contextlib import suppress
from typing import Any, Dict, Optional
from urllib.parse import parse_qs, urlsplit

# shazamio 0.9.0 hardcodes the `iphone` device segment for recognition. The
# project's own comparison (shazamio/ShazamIO pull request #258) measured
# repeated HTTP 429 answers with that profile and none with Android, and the
# fields read here do not depend on it; detailed track metadata is resolved
# through discover.py, which keeps the iPhone lookup on purpose.
TAG_REQUEST_URL = (
    "https://amp.shazam.com/discovery/v5/{language}/{endpoint_country}/{device}/-/tag"
    "/{uuid_1}/{uuid_2}?sync=true&webv3=true&sampling=true"
    "&connected=&shazamapiversion=v3&sharehub=true&hubv5minorversion=v5.1&hidelb=true&video=v3"
)
TAG_REQUEST_DEVICE = "android"

# Dolby stream formats the bundled shazamio_core decoder (symphonia) cannot
# read: E-AC-3 Atmos, AC-3 and TrueHD audio is handed to FFmpeg first and
# decoded into a temporary PCM WAV for fingerprinting. Every other codec keeps
# the existing direct recognition path.
DECODE_REQUIRED_CODECS = frozenset({"eac3", "ac3", "truehd"})

# A local ffprobe answers in well under a second; keep the bound small so a
# hung probe cannot eat most of the launcher's 30s startup budget.
PROBE_TIMEOUT_SECONDS = 5

_stage = "startup"
_stage_started = time.monotonic()
_timings: Dict[str, float] = {}


def mark_stage(stage: str) -> None:
    global _stage, _stage_started
    now = time.monotonic()
    _timings[_stage] = now - _stage_started
    _stage, _stage_started = stage, now
    print(json.dumps({"shazamStage": stage, "stage": stage, "timings": _timings}), file=sys.stderr, flush=True)


def first_non_empty(*values: Optional[str]) -> Optional[str]:
    for value in values:
        if value is None:
            continue
        text = str(value).strip()
        if text:
            return text
    return None


def apple_music_url(value: Any) -> Optional[str]:
    # Preserve the association supplied by Shazam; never substitute the Shazam key
    # for Apple's separate numeric song namespace.
    if isinstance(value, str):
        try:
            parsed = urlsplit(value)
            if parsed.scheme == "https" and parsed.hostname == "music.apple.com":
                song_id = parse_qs(parsed.query).get("i", [""])[0]
                parts = parsed.path.strip("/").split("/")
                direct_song = any(part == "song" and index + 1 < len(parts)
                                  and parts[index + 1].isascii() and parts[index + 1].isdigit()
                                  for index, part in enumerate(parts))
                if (song_id.isascii() and song_id.isdigit()) or direct_song:
                    return value
        except ValueError:
            return None
    elif isinstance(value, dict):
        for child in value.values():
            found = apple_music_url(child)
            if found:
                return found
    elif isinstance(value, list):
        for child in value:
            found = apple_music_url(child)
            if found:
                return found
    return None


def summarize_response(response: Dict[str, Any]) -> Dict[str, Any]:
    track = response.get("track") if isinstance(response, dict) else None
    if not isinstance(track, dict):
        return {
            "trackId": None,
            "title": None,
            "artist": None,
            "isrc": None,
            "url": None,
        }

    share = track.get("share") if isinstance(track.get("share"), dict) else {}
    return {
        "trackId": first_non_empty(track.get("key"), track.get("id"), track.get("track_id"), track.get("trackId")),
        "title": first_non_empty(track.get("title"), track.get("name")),
        "artist": first_non_empty(track.get("subtitle"), track.get("artist")),
        "isrc": first_non_empty(track.get("isrc")),
        "appleMusicUrl": apple_music_url(track),
        "url": first_non_empty(track.get("url"), share.get("href") if isinstance(share, dict) else None),
    }


class ShazamRateLimited(RuntimeError):
    """Shazam answered HTTP 429; the host must cool down instead of retrying."""


class AudioDecodeError(RuntimeError):
    """Audio could not be prepared for fingerprinting; never a match verdict."""


class DecodeWork:
    """Tracks one attempt's temporary decode target and FFmpeg process."""

    __slots__ = ("temp_path", "process", "decoded")

    def __init__(self) -> None:
        self.temp_path: Optional[str] = None
        self.process: Optional[asyncio.subprocess.Process] = None
        self.decoded = False


def resolve_tool(argument: Optional[str], name: str) -> Optional[str]:
    """Explicit launcher-provided path first, then the command on PATH."""
    if argument:
        return argument
    return shutil.which(name)


def make_temp_wav_path() -> str:
    """Unique per attempt: concurrent recognitions never share a decode target."""
    handle, path = tempfile.mkstemp(prefix="shazam-decode-", suffix=".wav")
    os.close(handle)
    return path


async def terminate_decode_process(process: Any) -> None:
    """Best-effort kill and reap; FFmpeg never outlives its budget or caller.

    The reap is bounded: a D-state process must not hold the recognizer's
    cleanup host-side, the 75s watchdog remains the backstop.
    """
    if process is None or process.returncode is not None:
        return
    with suppress(Exception):
        process.kill()
    with suppress(Exception):
        await asyncio.wait_for(process.wait(), 5)


async def probe_audio_codec(ffprobe: Optional[str], audio_path: str) -> Optional[str]:
    """Name of the first audio stream's codec, or None when undeterminable.

    An undeterminable codec keeps the existing direct recognition path: probing
    must never change behavior for formats that already fingerprint today.
    """
    if not ffprobe:
        return None
    try:
        probe = await asyncio.create_subprocess_exec(
            ffprobe, "-v", "error", "-select_streams", "a:0",
            "-show_entries", "stream=codec_name",
            "-of", "default=noprint_wrappers=1:nokey=1", audio_path,
            stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.DEVNULL,
        )
    except OSError as ex:
        print(f"shazam: ffprobe {ffprobe} could not be started; using the direct "
              f"fingerprint path ({ex})", file=sys.stderr, flush=True)
        return None
    try:
        stdout, _ = await probe.communicate()
    except asyncio.CancelledError:
        await terminate_decode_process(probe)
        raise
    except Exception as ex:
        await terminate_decode_process(probe)
        print(f"shazam: ffprobe failed while reading {audio_path}; using the direct "
              f"fingerprint path ({ex})", file=sys.stderr, flush=True)
        return None
    if probe.returncode != 0:
        print(f"shazam: ffprobe could not determine the audio codec of {audio_path}; "
              f"using the direct fingerprint path (exit code {probe.returncode})",
              file=sys.stderr, flush=True)
        return None
    for line in stdout.decode("utf-8", "replace").splitlines():
        codec = line.strip().lower()
        if codec:
            return codec
    print(f"shazam: ffprobe reported no audio stream for {audio_path}; "
          "using the direct fingerprint path", file=sys.stderr, flush=True)
    return None


async def decode_audio_to_wav(ffmpeg: str, audio_path: str, temp_path: str, work: DecodeWork) -> None:
    decode = await asyncio.create_subprocess_exec(
        ffmpeg,
        "-nostdin", "-y", "-hide_banner", "-loglevel", "error",
        "-i", audio_path,
        "-map", "0:a:0", "-f", "wav", "-acodec", "pcm_s16le", "-ac", "1", "-ar", "44100",
        temp_path,
        stdout=asyncio.subprocess.DEVNULL, stderr=asyncio.subprocess.PIPE,
    )
    work.process = decode
    try:
        _, stderr = await decode.communicate()
    except asyncio.CancelledError:
        await terminate_decode_process(decode)
        raise
    detail = stderr.decode("utf-8", "replace").strip()[:400]
    if decode.returncode != 0:
        raise AudioDecodeError(
            f"FFmpeg exited with code {decode.returncode}: {detail or 'no diagnostics'}")
    try:
        size = os.stat(temp_path).st_size
    except OSError:
        size = 0
    if size == 0:
        raise AudioDecodeError("FFmpeg produced no audio output")


def tag_request_payload(signature: Any) -> Dict[str, Any]:
    return {
        "timezone": signature.timezone,
        "signature": {"uri": signature.signature.uri, "samplems": signature.signature.samples},
        "timestamp": signature.timestamp,
        "context": {},
        "geolocation": {},
    }


async def request_tag(shazam: Any, signature: Any) -> Dict[str, Any]:
    return await shazam.http_client.request(
        "POST",
        TAG_REQUEST_URL.format(
            language=shazam.language,
            endpoint_country=shazam.endpoint_country,
            device=TAG_REQUEST_DEVICE,
            uuid_1=str(uuid.uuid4()).upper(),
            uuid_2=str(uuid.uuid4()).upper(),
        ),
        headers=shazam.headers(),
        json=tag_request_payload(signature),
    )


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Recognize audio with shazamio_core")
    parser.add_argument("audio_path", help="Path to an audio file")
    parser.add_argument("--language", default="en-US")
    parser.add_argument("--country", default="US")
    parser.add_argument("--timeout", type=float, default=25, help="Shazam HTTP request budget in seconds")
    parser.add_argument("--fingerprint-timeout", type=float, default=30)
    parser.add_argument(
        "--max-retries",
        type=int,
        default=6,
        help="HTTP retry attempts. Keep low for interactive capture so the whole "
             "recognition fits inside the caller's process timeout.",
    )
    parser.add_argument("--signature-seconds", type=int, default=10)
    parser.add_argument(
        "--ffmpeg",
        default=None,
        help="ffmpeg executable used to decode E-AC-3 audio into a temporary PCM WAV",
    )
    parser.add_argument(
        "--ffprobe",
        default=None,
        help="ffprobe executable used to detect codecs that need the decode path",
    )
    return parser.parse_args()


async def recognize_async(args: argparse.Namespace) -> Dict[str, Any]:
    # Imports belong to startup, not the fingerprint or network request budget.
    from aiohttp_retry import ExponentialRetry
    from shazamio import HTTPClient, RateLimited, SearchParams, Shazam

    signature_seconds = max(3, min(20, int(args.signature_seconds)))
    timeout_seconds = max(.01, float(args.timeout))
    max_retries = max(1, min(12, int(args.max_retries)))

    shazam = Shazam(
        language=args.language,
        endpoint_country=args.country,
        http_client=HTTPClient(
            retry_options=ExponentialRetry(
                # Cap the backoff below the overall deadline: a sleep longer than the
                # budget can only ever end in a timeout, never in a result.
                attempts=max_retries,
                max_timeout=max(1, timeout_seconds // 2),
                # A 429 is an IP-level throttle: retrying inside one short-lived
                # process only extends it. The host applies a shared cooldown.
                statuses={500, 502, 503, 504},
            ),
        ),
        segment_duration_seconds=signature_seconds,
    )

    # Detecting a codec that needs the decode path is startup work: it must not
    # consume the fingerprint deadline that bounds decoding and fingerprinting.
    # An undeterminable codec keeps the existing direct recognition path.
    try:
        decode_codec = await asyncio.wait_for(
            probe_audio_codec(resolve_tool(args.ffprobe, "ffprobe"), args.audio_path),
            timeout=PROBE_TIMEOUT_SECONDS,
        )
    except asyncio.TimeoutError:
        print(f"shazam: ffprobe did not answer within {PROBE_TIMEOUT_SECONDS}s; "
              "using the direct fingerprint path", file=sys.stderr, flush=True)
        decode_codec = None

    mark_stage("fingerprint")
    work = DecodeWork()

    async def prepare_and_recognize() -> Any:
        # Runs inside the fingerprint wait_for below, so audio preparation is
        # bounded by the same deadline as fingerprint generation itself.
        value = args.audio_path
        if decode_codec in DECODE_REQUIRED_CODECS:
            started = time.monotonic()
            ffmpeg = resolve_tool(args.ffmpeg, "ffmpeg")
            if not ffmpeg:
                raise AudioDecodeError(f"FFmpeg is not available to decode {decode_codec} audio")
            # Announce the target before decoding so the host can clean up
            # after a hard kill that takes this process down with it. Only a
            # kill inside the microseconds between mkstemp and this line can
            # miss the announcement.
            try:
                work.temp_path = make_temp_wav_path()
                print(json.dumps(
                    {"shazamStage": "fingerprint", "stage": "fingerprint", "decodeTempPath": work.temp_path}),
                    file=sys.stderr, flush=True)
            except (OSError, ValueError) as ex:
                raise AudioDecodeError(
                    f"could not create or announce the temporary decode file "
                    f"({type(ex).__name__}: {ex})") from ex
            try:
                await decode_audio_to_wav(ffmpeg, args.audio_path, work.temp_path, work)
            except OSError as ex:
                raise AudioDecodeError(
                    f"FFmpeg is not available to decode {decode_codec} audio "
                    f"({type(ex).__name__}: {ex})") from ex
            _timings["decode"] = time.monotonic() - started
            work.decoded = True
            value = work.temp_path
        return await shazam.core_recognizer.recognize_path(
            value=value,
            options=SearchParams(segment_duration_seconds=signature_seconds),
        )

    try:
        signature = await asyncio.wait_for(
            prepare_and_recognize(),
            timeout=max(.01, float(args.fingerprint_timeout)),
        )
    except asyncio.TimeoutError as ex:
        if work.temp_path is not None and not work.decoded:
            # The fingerprint budget expired while the audio was still being
            # prepared; report it as a decode failure, not as a fingerprint one.
            # The finally below performs the termination itself.
            raise AudioDecodeError(
                f"audio decode timed out after {args.fingerprint_timeout:g}s"
                + (" and FFmpeg was terminated" if work.process is not None else "")) from ex
        raise RuntimeError(f"Shazam fingerprint timeout after {args.fingerprint_timeout:g}s") from ex
    finally:
        # Success, failure and cancellation all terminate a still-running FFmpeg
        # and remove the temporary decode file.
        await terminate_decode_process(work.process)
        if work.temp_path:
            with suppress(OSError):
                os.unlink(work.temp_path)

    mark_stage("request")
    try:
        response = await asyncio.wait_for(
            request_tag(shazam, signature),
            timeout=timeout_seconds,
        )
    except asyncio.TimeoutError as ex:
        raise RuntimeError(f"Shazam request timeout after {timeout_seconds:g}s") from ex
    except RateLimited as ex:
        raise ShazamRateLimited(str(ex)) from ex

    mark_stage("complete")

    matches = response.get("matches") if isinstance(response, dict) else None
    matched = isinstance(matches, list) and len(matches) > 0

    return {
        "ok": True,
        "stage": "complete",
        "timings": _timings,
        "matched": matched,
        "matchesCount": len(matches) if isinstance(matches, list) else 0,
        "summary": summarize_response(response),
    }


def main() -> int:
    args = parse_args()

    try:
        result = asyncio.run(recognize_async(args))
        print(json.dumps(result, ensure_ascii=False))
        return 0
    except Exception as ex:  # pragma: no cover - CLI error surface
        _timings[_stage] = time.monotonic() - _stage_started
        audio_decode_failed = isinstance(ex, AudioDecodeError)
        stage = "decode" if audio_decode_failed else _stage
        failure: Dict[str, Any] = {
            "ok": False,
            "error": f"Shazam audio decode failed: {ex}" if audio_decode_failed else f"Shazam {_stage} failed: {ex}",
            "stage": stage,
            "timings": _timings,
        }
        if audio_decode_failed:
            failure["failureKind"] = "audio-decode"
        elif isinstance(ex, ShazamRateLimited):
            failure["rateLimited"] = True
            failure["failureKind"] = "network"
        elif _stage == "request":
            failure["failureKind"] = "network"
        elif _stage == "fingerprint":
            failure["failureKind"] = "fingerprint"
        print(json.dumps(failure))
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
