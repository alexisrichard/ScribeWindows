"""The worker loop: claim jobs from inbox/, run the stages, move to done/ or failed/.

Invariants enforced here:
- Exclusive lock — one worker, one job at a time (transcription uses most of the memory of a laptop).
- Never runs while the capture app is recording (see recording.py).
- Interrupted jobs resume: stale processing/ folders go back to inbox/ on startup,
  and progress.json prevents repeating completed stages.
"""

from __future__ import annotations

import logging
from logging.handlers import RotatingFileHandler
from pathlib import Path
import sys
import time

from . import diagnostics, jobs
from .config import Config
from .jobs import Job
from .recording import JobDeferred, recording_active
from .stages import PIPELINE, validate_track_roles
from .util import (
    atomic_write_json,
    rename_with_retry,
    try_lock,
    unlock,
)

log = logging.getLogger("scribe")


class WorkerBusy(Exception):
    pass


def acquire_lock(cfg: Config):
    """Exclusive, non-blocking. Returns the open file handle (keep it alive)."""
    cfg.state_dir.mkdir(parents=True, exist_ok=True)
    # "a", not "w": opening must not truncate a file that another worker has
    # locked. On Windows that truncation can fail with a lock violation.
    handle = open(cfg.worker_lock, "a")
    if not try_lock(handle):
        handle.close()
        raise WorkerBusy("another worker holds the lock")
    return handle


def requeue(cfg: Config, name: str, language: str | None = None) -> str:
    """Return one interrupted or failed job to the inbox under the worker lock."""
    if diagnostics.display_id(name) == "unknown":
        raise ValueError("Expected the job ID shown by scribe status.")
    job_id = name.split("-attempt", 1)[0]
    if language is not None:
        cfg.locale_for(language)
    lock = acquire_lock(cfg)
    try:
        target = cfg.inbox / job_id
        choices = [target, cfg.processing / job_id, cfg.failed / name]
        found = [path for path in choices if path.exists() or path.is_symlink()]
        if len(found) != 1 or (cfg.done / job_id).exists():
            raise ValueError("Expected one pending or failed job with this ID.")
        path = found[0]
        if (path.name != name or path.is_symlink() or path.is_junction()
                or not path.is_dir() or jobs.discard_requested(cfg, path)):
            raise ValueError("Cannot resume this job.")
        job = Job(path)
        meta = job.meta()
        if meta["job_id"] != job_id or meta["schema_version"] != 1:
            raise ValueError("Job identity mismatch.")
        if language is not None:
            atomic_write_json(job.meta_path, {**meta, "language": language, "language_source": "user"})
        if path != target:
            cfg.inbox.mkdir(parents=True, exist_ok=True)
            rename_with_retry(path, target)
        return job_id
    finally:
        unlock(lock)
        lock.close()


def _refresh_progress(cfg: Config, job: Job) -> None:
    """Reconcile checkpoints with the durable pin even after an interrupted retry."""
    progress = job.progress()
    stages = progress["stages"]
    transcribed = stages.get("transcribe", {})
    echo = stages.get("echo")
    invalidate = set()
    if transcribed:
        meta = job.meta()
        language = meta["language"]
        locale = cfg.locale_for(language)
        explicit = meta.get("language_source") == "user"
        if (transcribed.get("language", language) != language
                or transcribed.get("locale", locale) != locale
                or (explicit and transcribed.get("language_source") != "user")):
            invalidate.update(("transcribe", "check", "diarize", "echo"))
    if echo and echo.get("skipped") != "not a dual-track job":
        was_enabled = echo.get("skipped") != "disabled in config"
        if was_enabled != cfg.echo_enabled:
            invalidate.add("echo")
    if not cfg.echo_enabled and (job.work / "echo.json").exists():
        invalidate.add("echo")
    if invalidate:
        invalidate.update(("merge", "render", "publish", "archive"))
        for key in invalidate:
            stages.pop(key, None)
        atomic_write_json(job.progress_path, progress)


def process_job(cfg: Config, job: Job) -> None:
    if jobs.discard_requested(cfg, job.path):
        raise JobDeferred("the capture app requested deletion")
    _refresh_progress(cfg, job)
    for stage_name, stage_fn in PIPELINE:
        if jobs.discard_requested(cfg, job.path):
            raise JobDeferred("the capture app requested deletion")
        if job.stage_done(stage_name):
            if stage_name == "validate":
                # Jobs validated by an older worker can still contain a lone mic.
                validate_track_roles(job.meta())
            log.info("%s: %s already complete, skipping", job.id, stage_name)
            continue
        # The engine also checks between tracks and while a tool runs.
        if recording_active(cfg):
            raise JobDeferred(f"recording started before stage {stage_name}")
        log.info("%s: %s…", job.id, stage_name)
        result = stage_fn(cfg, job)
        job.mark_stage(stage_name, **(result or {}))


def _pending(cfg: Config):
    """Scan once per sorted batch. Recheck each job before the claim."""
    while not recording_active(cfg):
        pending = jobs.scan_inbox(cfg)
        if not pending:
            return
        for path in pending:
            if recording_active(cfg):
                return
            if (path / "meta.json").is_file() and not jobs.discard_requested(cfg, path):
                yield path


def drain(cfg: Config) -> int:
    """Process everything in inbox/. Returns the number of jobs completed."""
    for directory in cfg.job_dirs():
        directory.mkdir(parents=True, exist_ok=True)

    try:
        lock = acquire_lock(cfg)
    except WorkerBusy:
        log.info("worker already running; exiting")
        return 0

    completed = 0
    try:
        jobs.recover_stale(cfg)
        jobs.prune_done(cfg)
        _sweep_tmp(cfg)

        for path in _pending(cfg):
            try:
                job = jobs.claim(cfg, path)
            except FileNotFoundError:
                # The capture app can withdraw a job between the scan and the rename.
                if path.exists():
                    raise
                continue
            try:
                process_job(cfg, job)
            except JobDeferred as e:
                log.info("%s: deferred (%s), returning to inbox", job.id, e)
                rename_with_retry(job.path, cfg.inbox / job.id)
                break
            except Exception as error:
                # Tool output and exception text can include meeting content.
                jobs.to_failed(cfg, job, stage=_current_stage(job), error=error)
                continue
            jobs.to_done(cfg, job)
            completed += 1
    finally:
        # Unlock before close: Windows may release a lock late when only the
        # handle closes, and the next run would then report the worker busy.
        unlock(lock)
        lock.close()
    return completed


# The capture app writes this file into every staging folder it creates in
# .tmp/ (JobWriter.OwnerMarker in the C# code). Such a folder holds the only
# copy of a recording: the capture app recovers it, or a human does.
CAPTURE_OWNER_MARKER = ".scribe-capture-owner"


def _sweep_tmp(cfg: Config) -> None:
    """Remove staging folders abandoned by a crashed `scribe process` (>1 day old).

    Such a folder holds copies; the original files stay where the user had
    them. Anything younger may still be mid-assembly — leave it alone. A folder
    that the capture app owns is never removed (invariant #1: never delete
    source audio until the archive copy is verified).
    """
    import shutil
    import time

    if not cfg.tmp.exists():
        return
    cutoff = time.time() - 86400
    for p in cfg.tmp.iterdir():
        if p.is_dir() and p.stat().st_mtime < cutoff:
            if (p / CAPTURE_OWNER_MARKER).exists():
                log.warning("staging folder %s belongs to the capture app and is over a "
                            "day old; left in place for the capture app's recovery", p.name)
                continue
            log.info("sweeping abandoned staging folder %s", p.name)
            try:
                shutil.rmtree(p)
            except OSError:
                # Housekeeping only. On Windows a scanner can hold a file open
                # for a moment; the next run tries again. It must not stop the
                # worker from draining the inbox.
                log.warning("could not sweep %s, will retry next run", p.name)


def _current_stage(job: Job) -> str:
    progress = job.progress()
    if not isinstance(progress, dict) or not isinstance(progress.get("stages"), dict):
        return "progress"
    done = progress["stages"]
    for stage_name, _ in PIPELINE:
        if stage_name not in done:
            return stage_name
    return "cleanup"


class WorkerLog(RotatingFileHandler):
    """Rotate weekly or at 1 MiB. Enforce expiry on the next write."""

    week = 7 * 86400

    def __init__(self, path: Path):
        super().__init__(path, maxBytes=1_048_576, backupCount=1, encoding="utf-8", delay=True)
        self.previous = Path(self.baseFilename + ".1")

    @staticmethod
    def age(path: Path) -> float:
        try:
            info = path.stat()
        except FileNotFoundError:
            return 0
        # macOS and Windows expose the creation time. Also handle copied older logs.
        return time.time() - min(getattr(info, "st_birthtime", info.st_mtime), info.st_mtime)

    def shouldRollover(self, record):
        if self.age(self.previous) >= 2 * self.week:
            self.previous.unlink(missing_ok=True)
        return self.age(Path(self.baseFilename)) >= self.week or super().shouldRollover(record)

    def rotate(self, source, dest):
        # Never log a retry through the very handler trying to rotate.
        if Path(source).exists():
            rename_with_retry(Path(source), Path(dest), replace=True, log_retries=False)

    def doRollover(self):
        super().doRollover()
        if self.age(self.previous) >= 2 * self.week:
            self.previous.unlink(missing_ok=True)


def setup_logging(cfg: Config | None, verbose: bool = False) -> None:
    handlers: list[logging.Handler] = [logging.StreamHandler(sys.stderr)]
    if cfg is not None:
        cfg.state_dir.mkdir(parents=True, exist_ok=True)
        handlers.append(WorkerLog(cfg.worker_log))
    logging.basicConfig(
        level=logging.DEBUG if verbose else logging.INFO,
        format="%(asctime)s %(levelname)s %(message)s",
        handlers=handlers,
        force=True,
    )
