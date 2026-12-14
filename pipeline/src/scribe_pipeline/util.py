"""Small shared helpers: atomic writes, renames, locks, checksums, subprocess, ffprobe.

The pipeline runs on Windows and on macOS (macOS for development). Every
platform difference lives in this module, behind one helper each:

* `try_lock` / `unlock`: `msvcrt.locking` on Windows, `fcntl.flock` elsewhere.
* `rename_with_retry`: Windows refuses a rename while another process (for
  example Defender or the search indexer) holds a file open. The helper retries
  for a short, bounded time, then raises.
* `notify`: on Windows the tray app watches `failed/` and shows the
  notification, so this module only logs.
"""

from __future__ import annotations

import hashlib
import json
import logging
import os
import subprocess
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

log = logging.getLogger("scribe")

# Read at call time, so a test can set it to exercise the Windows branch.
WINDOWS = sys.platform == "win32"

# 10 tries, with a delay that doubles from 0.05 s up to 1.0 s: about 5 s in
# total. A scan by Defender or the indexer usually ends within a second. A
# lock that stays longer is a real problem, and the caller must see it.
RENAME_ATTEMPTS = 10
RENAME_FIRST_DELAY_S = 0.05
RENAME_MAX_DELAY_S = 1.0


class ToolError(Exception):
    """Only the diagnostic code and an optional index can enter a failure report."""

    def __init__(self, message: str, *, code: str = "tool", segment: int | None = None):
        super().__init__(message)
        self.code = code
        self.segment = segment


def atomic_write_bytes(path: Path, data: bytes) -> None:
    """Write via temp file + fsync + rename on the same filesystem.

    Anything watching `path`'s directory (the worker on inbox/, a sync tool on the
    vault) must never see a partial file.
    """
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_name(f".{path.name}.tmp")
    with open(tmp, "wb") as f:
        f.write(data)
        f.flush()
        os.fsync(f.fileno())
    # os.replace, not os.rename: on Windows os.rename fails when `path` exists.
    rename_with_retry(tmp, path, replace=True)


def atomic_write_text(path: Path, text: str) -> None:
    atomic_write_bytes(path, text.encode("utf-8"))


def atomic_write_json(path: Path, obj: object) -> None:
    atomic_write_bytes(path, json.dumps(obj, indent=2, ensure_ascii=False).encode("utf-8") + b"\n")


def read_json(path: Path) -> dict:
    with open(path, "rb") as f:
        return json.load(f)


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        while chunk := f.read(1024 * 1024):
            h.update(chunk)
    return h.hexdigest()


def rename_with_retry(src: Path, dst: Path, *, replace: bool = False, log_retries: bool = True) -> None:
    """Rename `src` to `dst`, and retry while the OS refuses with PermissionError.

    `replace=False` (job folders) uses os.rename: it never overwrites an
    existing target on Windows. `replace=True` (files) uses os.replace, which
    overwrites the target on every platform.

    On Windows a rename fails with PermissionError while another process holds
    a file open, for example Defender or the search indexer scanning a new
    file. The retry is bounded (RENAME_ATTEMPTS, about 5 s). After the last
    attempt the error goes to the caller: a job that cannot move must not
    vanish quietly. Any other OSError (for example FileExistsError) is raised
    at once.
    """
    move = os.replace if replace else os.rename
    delay = RENAME_FIRST_DELAY_S
    for attempt in range(1, RENAME_ATTEMPTS + 1):
        try:
            move(src, dst)
            return
        except PermissionError:
            if attempt == RENAME_ATTEMPTS:
                if log_retries:
                    log.error("rename still refused after %d attempts", attempt)
                raise
            if log_retries:
                log.warning("rename refused, retry %d of %d in %.2fs",
                            attempt, RENAME_ATTEMPTS - 1, delay)
            time.sleep(delay)
            delay = min(delay * 2, RENAME_MAX_DELAY_S)


def try_lock(handle) -> bool:
    """Take an exclusive, non-blocking lock on an open file.

    Returns True when this handle now holds the lock, and False when another
    handle holds it. The lock lasts until `unlock` or until the handle closes.
    Windows: `msvcrt.locking` on the first byte. Elsewhere: `fcntl.flock`.
    """
    if WINDOWS:
        import msvcrt

        handle.seek(0)
        try:
            msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
        except OSError:
            return False
        return True

    import fcntl

    try:
        fcntl.flock(handle, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except BlockingIOError:
        return False
    return True


def unlock(handle) -> None:
    """Release a lock that `try_lock` took. The handle stays open."""
    if WINDOWS:
        import msvcrt

        handle.seek(0)
        msvcrt.locking(handle.fileno(), msvcrt.LK_UNLCK, 1)
        return

    import fcntl

    fcntl.flock(handle, fcntl.LOCK_UN)


def no_window() -> dict:
    """subprocess keyword arguments that stop a tool from opening a console.

    On Windows, a console program started from a process without a console
    (the tray app, pythonw) opens a new console window. A user who closes it
    kills the tool. Elsewhere this is empty.
    """
    # 0x08000000 is CREATE_NO_WINDOW; the subprocess constant exists only on Windows.
    return {"creationflags": getattr(subprocess, "CREATE_NO_WINDOW", 0x08000000)} if WINDOWS else {}


def run(cmd: list[str], timeout_s: float | None = None) -> subprocess.CompletedProcess:
    """Run a tool, discarding diagnostic output that can contain speech.

    The tools write UTF-8 (the calendar helper's JSON, ffmpeg's messages).
    The encoding is explicit: without it, Windows decodes with the ANSI code
    page, and an accented event title becomes garbage or a decode error.
    """
    try:
        proc = subprocess.run(cmd, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, encoding="utf-8",
                              errors="replace", timeout=timeout_s, **no_window())
    except FileNotFoundError:
        raise ToolError("tool not found, check the configured executable") from None
    except OSError:
        # Not executable, a folder, or (Windows) not a Win32 program, for
        # example a .cmd or .ps1 helper. Callers handle ToolError; a bare
        # OSError would send a job to failed/ from an optional helper.
        raise ToolError("cannot run the configured tool") from None
    except subprocess.TimeoutExpired:
        raise ToolError(f"tool timed out after {timeout_s}s", code="timeout") from None
    if proc.returncode != 0:
        raise ToolError(f"tool exited with code {proc.returncode}")
    return proc


def ffprobe_duration_s(ffprobe: str, audio: Path) -> float:
    proc = run([
        ffprobe, "-v", "error",
        "-show_entries", "format=duration",
        "-of", "default=noprint_wrappers=1:nokey=1",
        str(audio),
    ])
    try:
        return float(proc.stdout.strip())
    except ValueError:
        raise ToolError("ffprobe returned no duration") from None


def utc_now() -> datetime:
    return datetime.now(timezone.utc)


def iso_utc(dt: datetime) -> str:
    return dt.astimezone(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def parse_iso(s: str) -> datetime:
    dt = datetime.fromisoformat(s.replace("Z", "+00:00"))
    if dt.tzinfo is None:
        dt = dt.replace(tzinfo=timezone.utc)
    return dt


def hms(seconds: float) -> str:
    total = int(seconds)
    return f"{total // 3600:02d}:{(total % 3600) // 60:02d}:{total % 60:02d}"


def notify(title: str, message: str) -> None:
    """User notification. Best-effort: never raises.

    Windows: log only. The tray app watches `failed/` and shows the
    notification, because a background worker cannot reliably show one.
    macOS (development runs): osascript.
    """
    if WINDOWS:
        log.warning("notification handled by the tray app")
        return
    try:
        subprocess.run(
            ["osascript", "-e",
             f'display notification "{_esc(message)}" with title "{_esc(title)}"'],
            capture_output=True, timeout=10,
        )
    except Exception:
        log.warning("notification failed")


def _esc(s: str) -> str:
    return s.replace("\\", "\\\\").replace('"', '\\"')
