"""The Windows helpers in util.py: lock, retrying rename, replace, notify, run.

These run on every platform. The Windows branch of the lock helper runs
against a stand-in `msvcrt` module, so it proves the call shape only: the
real byte-range lock needs a Windows machine.
"""

import ast
import logging
import os
import shutil
import subprocess
import sys
import types
from pathlib import Path

import pytest
from tests.conftest import make_job

from scribe_pipeline import jobs, stages, util, worker


def fake_os(**overrides):
    """util's view of `os`, with some calls replaced. Only util sees it."""
    return types.SimpleNamespace(**{"rename": os.rename, "replace": os.replace,
                                    "fsync": os.fsync, **overrides})


@pytest.fixture
def no_sleep(monkeypatch):
    slept = []
    monkeypatch.setattr(util, "time", types.SimpleNamespace(sleep=slept.append))
    return slept


# --- lock -------------------------------------------------------------------

class TestLock:
    def test_second_handle_cannot_take_a_held_lock(self, tmp_path):
        path = tmp_path / "worker.lock"
        with open(path, "a") as first, open(path, "a") as second:
            assert util.try_lock(first) is True
            assert util.try_lock(second) is False
            util.unlock(first)
            assert util.try_lock(second) is True

    def test_worker_refuses_to_start_while_another_holds_the_lock(self, cfg):
        handle = worker.acquire_lock(cfg)
        try:
            with pytest.raises(worker.WorkerBusy):
                worker.acquire_lock(cfg)
        finally:
            handle.close()
        worker.acquire_lock(cfg).close()   # released on close

    def test_status_reports_the_lock_without_taking_it(self, cfg):
        from scribe_pipeline.cli import _lock_held

        assert _lock_held(cfg) is False          # no lock file yet
        handle = worker.acquire_lock(cfg)
        try:
            assert _lock_held(cfg) is True
        finally:
            handle.close()
        assert _lock_held(cfg) is False          # the probe released its own lock

    def test_windows_branch_locks_one_byte_without_blocking(self, tmp_path, monkeypatch):
        calls = []
        held = set()

        def locking(fd, mode, nbytes):
            calls.append((mode, nbytes, os.lseek(fd, 0, os.SEEK_CUR)))
            if mode == "NBLCK":
                if "byte0" in held:
                    raise PermissionError(13, "locked")
                held.add("byte0")
            elif mode == "UNLCK":
                held.discard("byte0")

        monkeypatch.setitem(sys.modules, "msvcrt",
                            types.SimpleNamespace(LK_NBLCK="NBLCK", LK_UNLCK="UNLCK",
                                                  locking=locking))
        monkeypatch.setattr(util, "WINDOWS", True)
        path = tmp_path / "worker.lock"
        path.write_text("x")
        with open(path, "a") as first, open(path, "a") as second:
            assert util.try_lock(first) is True
            assert util.try_lock(second) is False    # OSError means "held elsewhere"
            util.unlock(first)
        # Non-blocking mode, one byte, always at offset 0 (the "a" handle
        # starts at the end of the file; the helper seeks back).
        assert calls == [("NBLCK", 1, 0), ("NBLCK", 1, 0), ("UNLCK", 1, 0)]

    def test_no_module_imports_a_posix_only_module_at_import_time(self):
        """`import fcntl` at the top of a module fails on Windows before any
        code runs. The platform modules may only be imported inside util's
        helpers, behind the platform check."""
        posix_only = {"fcntl", "pwd", "grp", "termios", "resource", "msvcrt"}
        src = Path(util.__file__).parent
        for module in src.glob("*.py"):
            tree = ast.parse(module.read_text(encoding="utf-8"))
            for node in tree.body:
                names = ([a.name for a in node.names] if isinstance(node, ast.Import)
                         else [node.module] if isinstance(node, ast.ImportFrom) else [])
                assert not posix_only & set(names), f"{module.name} imports {names} at top level"


# --- rename with retry -------------------------------------------------------

class TestRenameWithRetry:
    def test_retries_while_a_scanner_holds_a_file(self, tmp_path, monkeypatch, no_sleep):
        src, dst = tmp_path / "a", tmp_path / "b"
        src.mkdir()
        attempts = []

        def flaky(a, b):
            attempts.append(a)
            if len(attempts) < 3:
                raise PermissionError(13, "The process cannot access the file")
            os.rename(a, b)

        monkeypatch.setattr(util, "os", fake_os(rename=flaky))
        util.rename_with_retry(src, dst)
        assert dst.is_dir() and not src.exists()
        assert len(attempts) == 3
        assert no_sleep == [0.05, 0.1]

    def test_gives_up_after_a_bounded_time_and_raises(self, tmp_path, monkeypatch,
                                                      no_sleep, caplog):
        src = tmp_path / "a"
        src.mkdir()
        attempts = []

        def locked(a, b):
            attempts.append(a)
            raise PermissionError(13, "Access is denied")

        monkeypatch.setattr(util, "os", fake_os(rename=locked))
        with caplog.at_level(logging.WARNING, logger="scribe"):
            with pytest.raises(PermissionError):
                util.rename_with_retry(src, tmp_path / "b")
        assert len(attempts) == util.RENAME_ATTEMPTS == 10
        assert len(no_sleep) == 9
        assert 4.0 <= sum(no_sleep) <= 6.0          # about 5 s, never unbounded
        assert "still refused after 10 attempts" in caplog.text   # never silent
        assert src.exists()                          # the job did not vanish

    def test_other_errors_are_not_retried(self, tmp_path, monkeypatch, no_sleep):
        attempts = []

        def exists(a, b):
            attempts.append(a)
            raise FileExistsError(17, "Cannot create a file when that file already exists")

        monkeypatch.setattr(util, "os", fake_os(rename=exists))
        with pytest.raises(FileExistsError):
            util.rename_with_retry(tmp_path / "a", tmp_path / "b")
        assert len(attempts) == 1 and no_sleep == []

    def test_a_job_folder_rename_never_overwrites_a_job(self, tmp_path):
        src, dst = tmp_path / "a", tmp_path / "b"
        src.mkdir()
        dst.mkdir()
        (dst / "meta.json").write_text("{}")
        with pytest.raises(OSError):
            util.rename_with_retry(src, dst)
        assert (dst / "meta.json").exists() and src.exists()

    @pytest.mark.parametrize("move", ["claim", "recover", "done", "failed"])
    def test_every_job_move_goes_through_the_retry(self, cfg, monkeypatch, no_sleep, move):
        attempts = []

        def flaky(a, b):
            attempts.append(a)
            if len(attempts) == 1:
                raise PermissionError(13, "held by a scanner")
            os.rename(a, b)

        monkeypatch.setattr(util, "os", fake_os(rename=flaky))
        monkeypatch.setattr(jobs, "notify", lambda *a: None)
        if move == "claim":
            job_dir = make_job(cfg, in_dir="inbox").path
            target = jobs.claim(cfg, job_dir).path
        elif move == "recover":
            job_dir = make_job(cfg).path
            jobs.recover_stale(cfg)
            target = cfg.inbox / job_dir.name
        elif move == "done":
            job = make_job(cfg)
            job_dir = job.path
            jobs.to_done(cfg, job)
            target = cfg.done / job_dir.name
        else:
            job = make_job(cfg)
            job_dir = job.path
            jobs.to_failed(cfg, job, stage="probe", error=RuntimeError("boom"))
            target = cfg.failed / job_dir.name
        assert target.is_dir() and not job_dir.exists()
        assert len(attempts) == 2


# --- os.replace over an existing target --------------------------------------

def windows_rename(a, b):
    """os.rename with Windows semantics: refuse when the target exists."""
    if os.path.exists(b):
        raise FileExistsError(17, "Cannot create a file when that file already exists")
    os.rename(a, b)


class TestReplaceOverExistingTarget:
    def test_atomic_write_replaces_an_existing_file(self, tmp_path, monkeypatch):
        monkeypatch.setattr(util, "os", fake_os(rename=windows_rename))
        target = tmp_path / "progress.json"
        target.write_text("old")
        util.atomic_write_text(target, "new")
        assert target.read_text(encoding="utf-8") == "new"
        assert sorted(p.name for p in tmp_path.iterdir()) == ["progress.json"]

    def test_archive_copy_replaces_a_partial_destination(self, tmp_path, monkeypatch):
        """A crash after the archive rename but before the stage record leaves
        the destination in place; the resumed copy must replace it."""
        monkeypatch.setattr(util, "os", fake_os(rename=windows_rename))
        source = tmp_path / "mix.opus"
        source.write_bytes(b"opus bytes")
        dest = tmp_path / "archive" / "mix.opus"
        dest.parent.mkdir()
        dest.write_bytes(b"older copy")
        stages._copy_verified(source, dest)
        assert dest.read_bytes() == b"opus bytes"

    def test_os_replace_overwrites_where_os_rename_may_refuse(self, tmp_path):
        a, b = tmp_path / "a", tmp_path / "b"
        a.write_text("new")
        b.write_text("old")
        util.rename_with_retry(a, b, replace=True)
        assert b.read_text(encoding="utf-8") == "new" and not a.exists()


# --- notify, run, housekeeping ---------------------------------------------------

class TestNotify:
    def test_windows_omits_notification_body_and_runs_nothing(self, monkeypatch, caplog):
        monkeypatch.setattr(util, "WINDOWS", True)
        monkeypatch.setattr(util.subprocess, "run",
                            lambda *a, **k: pytest.fail("no osascript on Windows"))
        with caplog.at_level(logging.WARNING, logger="scribe"):
            util.notify("scribe: job failed", "job x failed at probe")
        assert "tray app" in caplog.text
        assert "job x failed at probe" not in caplog.text

    def test_macos_uses_osascript(self, monkeypatch):
        calls = []
        monkeypatch.setattr(util, "WINDOWS", False)
        monkeypatch.setattr(util.subprocess, "run", lambda cmd, **k: calls.append(cmd))
        util.notify("t", 'say "hi"')
        assert calls and calls[0][0] == "osascript"


class TestRun:
    def test_tool_output_is_decoded_as_utf8(self, monkeypatch):
        """Windows decodes with the ANSI code page unless told otherwise."""
        seen = {}
        real_run = subprocess.run

        def spy(cmd, **kwargs):
            seen.update(kwargs)
            return real_run(cmd, **kwargs)

        monkeypatch.setattr(util.subprocess, "run", spy)
        proc = util.run([sys.executable, "-c",
                         "import sys; sys.stdout.buffer.write('Réunion — été'.encode('utf-8'))"])
        assert seen["encoding"] == "utf-8"
        assert proc.stdout == "Réunion — été"

    def test_missing_tool_is_a_tool_error(self, tmp_path):
        with pytest.raises(util.ToolError, match="tool not found"):
            util.run([str(tmp_path / "no-such-tool")])


class TestHousekeepingNeverStopsTheWorker:
    def test_prune_skips_a_folder_it_cannot_remove(self, cfg, monkeypatch):
        old = cfg.done / "2026-01-01T000000Z-aaaaaa"
        old.mkdir()
        os.utime(old, (0, 0))

        def locked(path, *a, **k):
            raise PermissionError(13, "held by a scanner")

        monkeypatch.setattr(shutil, "rmtree", locked)
        assert jobs.prune_done(cfg) == 0
        assert old.exists()

    def test_sweep_skips_a_folder_it_cannot_remove(self, cfg, monkeypatch):
        old = cfg.tmp / "2026-01-01T000000Z-aaaaaa"
        old.mkdir()
        os.utime(old, (0, 0))

        def locked(path, *a, **k):
            raise PermissionError(13, "held by a scanner")

        monkeypatch.setattr(shutil, "rmtree", locked)
        worker._sweep_tmp(cfg)
        assert old.exists()


# --- review follow-ups ---------------------------------------------------------

@pytest.fixture
def refuse_once(monkeypatch, no_sleep):
    """Make the real os.rename/os.replace refuse ONE matching rename with
    PermissionError, the way Windows does while a scanner holds a file. A
    call site that does not retry then fails; one that retries succeeds.
    Patched on the os module itself, so a plain Path.rename sees it too."""
    real = {"rename": os.rename, "replace": os.replace}
    state = {"refused": 0}

    def install(predicate):
        def make(name):
            def flaky(a, b, *args, **kwargs):
                if state["refused"] == 0 and predicate(Path(a), Path(b)):
                    state["refused"] += 1
                    raise PermissionError(13, "held by a scanner")
                return real[name](a, b, *args, **kwargs)
            return flaky
        monkeypatch.setattr(os, "rename", make("rename"))
        monkeypatch.setattr(os, "replace", make("replace"))
        return state
    return install


class TestEveryRenameSiteRetries:
    def test_deferred_job_goes_back_to_the_inbox(self, cfg, monkeypatch, refuse_once):
        state = refuse_once(lambda a, b: b.parent == cfg.inbox)
        make_job(cfg, in_dir="inbox")

        def defer(cfg, job):
            raise worker.JobDeferred("recording started")

        monkeypatch.setattr(worker, "process_job", defer)
        assert worker.drain(cfg) == 0
        assert state["refused"] == 1
        assert [p.name for p in cfg.inbox.iterdir()] == ["2026-08-14T093012Z-a1b2c3"]

    def test_enqueue_moves_the_staging_folder(self, cfg, tmp_path, monkeypatch, refuse_once):
        from scribe_pipeline import enqueue as enqueue_mod

        state = refuse_once(lambda a, b: a.parent == cfg.tmp and b.parent == cfg.inbox)
        audio = tmp_path / "talk.wav"
        audio.write_bytes(b"RIFF fake")
        monkeypatch.setattr(enqueue_mod, "ffprobe_duration_s", lambda tool, path: 120.0)
        job_id = enqueue_mod.enqueue(cfg, single=audio, language="fr")
        assert state["refused"] == 1
        assert (cfg.inbox / job_id / "meta.json").exists()

    def test_whisper_downsample_rename(self, cfg, tmp_path, monkeypatch, refuse_once):
        import json

        from scribe_pipeline import engines
        from scribe_pipeline.config import Config

        state = refuse_once(lambda a, b: a.name.endswith(".wav.part"))
        model = tmp_path / "m.bin"
        model.write_bytes(b"x")
        vad = tmp_path / "v.bin"
        vad.write_bytes(b"x")
        whisper = Config(**{**cfg.__dict__, "whisper_model": model, "whisper_vad_model": vad})

        def fake_run(cmd, timeout_s=None, **kwargs):
            if cmd[0] == "whisper-cli":
                prefix = Path(cmd[cmd.index("-of") + 1])
                prefix.with_suffix(".json").write_text(json.dumps({"transcription": []}))
            else:
                Path(cmd[-1]).write_bytes(b"RIFF")

        monkeypatch.setattr(engines, "run", fake_run)
        engines.transcribe_track(whisper, tmp_path / "a.wav", language="fr", locale="fr-FR",
                                 out=tmp_path / "o.json", work_prefix=tmp_path / "w",
                                 duration_s=60)
        assert state["refused"] == 1
        assert (tmp_path / "o.json").exists()

    def test_archive_encode_rename(self, cfg, monkeypatch, refuse_once):
        state = refuse_once(lambda a, b: a.name == ".mix.opus.tmp")
        job = make_job(cfg)
        job.work.mkdir()
        monkeypatch.setattr(stages, "run_audio",
                            lambda cmd, *, cfg, timeout_s: Path(cmd[-1]).write_bytes(b"opus"))
        monkeypatch.setattr(stages, "ffprobe_duration_s", lambda *_: 60.0)
        stages._encode_mix(cfg, job, job.meta(), job.work / "mix.opus", 60.0)
        assert state["refused"] == 1
        assert (job.work / "mix.opus").read_bytes() == b"opus"


class TestSweepKeepsCaptureFolders:
    def test_a_capture_owned_folder_is_never_removed(self, cfg):
        """Invariant #1: the capture app records into .tmp/, so an old folder
        there can hold the only copy of a meeting."""
        owned = cfg.tmp / "2026-01-01T000000Z-cccccc"
        owned.mkdir()
        (owned / worker.CAPTURE_OWNER_MARKER).write_text("")
        (owned / "sys.wav").write_bytes(b"RIFF the only copy")
        os.utime(owned, (0, 0))
        abandoned = cfg.tmp / "2026-01-01T000000Z-eeeeee"
        abandoned.mkdir()
        (abandoned / "audio.wav").write_bytes(b"RIFF a copy made by scribe process")
        os.utime(abandoned, (0, 0))

        worker._sweep_tmp(cfg)
        assert (owned / "sys.wav").exists()
        assert not abandoned.exists()


class TestRecordingGateUnreadable:
    def test_fresh_unreadable_file_defers(self, cfg):
        cfg.state_dir.mkdir(parents=True, exist_ok=True)
        cfg.recording_state.write_text('{"recording": tr')      # half written
        assert worker.recording_active(cfg) is True

    def test_locked_file_defers(self, cfg, monkeypatch):
        cfg.state_dir.mkdir(parents=True, exist_ok=True)
        cfg.recording_state.write_text('{"recording": false}')

        def locked(path):
            raise PermissionError(13, "being used by another process")

        monkeypatch.setattr("scribe_pipeline.recording.read_json", locked)
        assert worker.recording_active(cfg) is True

    def test_old_unreadable_file_does_not_wedge(self, cfg):
        cfg.state_dir.mkdir(parents=True, exist_ok=True)
        cfg.recording_state.write_text("garbage")
        os.utime(cfg.recording_state, (0, 0))
        assert worker.recording_active(cfg) is False


class TestToolThatCannotRun:
    def test_a_folder_as_a_tool_is_a_tool_error(self, tmp_path):
        with pytest.raises(util.ToolError, match="cannot run"):
            util.run([str(tmp_path)])

    def test_a_calendar_helper_that_cannot_run_gives_an_untitled_note(self, cfg, tmp_path):
        from scribe_pipeline.config import Config

        helper = tmp_path / "scribe-cal.cmd"
        helper.write_text("@echo off\n")      # not executable here; not an .exe on Windows
        helper.chmod(0o644)
        with_helper = Config(**{**cfg.__dict__, "tool_cal": str(helper)})
        job = make_job(cfg)
        job.work.mkdir()
        assert stages.enrich(with_helper, job)["matched"] is False


class TestNoConsoleWindow:
    def test_windows_tools_start_without_a_console(self, monkeypatch):
        seen = {}

        def spy(cmd, **kwargs):
            seen.update(kwargs)
            return subprocess.CompletedProcess(cmd, 0, "", "")

        monkeypatch.setattr(util, "WINDOWS", True)
        monkeypatch.setattr(util.subprocess, "run", spy)
        util.run(["ffmpeg", "-version"])
        assert seen["creationflags"] == 0x08000000

    def test_elsewhere_no_flag_is_passed(self, monkeypatch):
        monkeypatch.setattr(util, "WINDOWS", False)
        assert util.no_window() == {}


def test_locked_worker_log_retries_without_logging_its_own_retry(tmp_path, monkeypatch, caplog):
    from scribe_pipeline.worker import WorkerLog

    path = tmp_path / "worker.log"
    path.write_bytes(b"x" * 1_048_576)
    move = util.os.replace
    calls = []

    def interrupted(source, dest):
        calls.append(dest)
        if len(calls) == 1:
            raise PermissionError("busy")
        move(source, dest)

    monkeypatch.setattr(util.os, "replace", interrupted)
    monkeypatch.setattr(util.time, "sleep", lambda _: None)
    handler = WorkerLog(path)
    try:
        handler.emit(logging.makeLogRecord({"msg": "fresh"}))
    finally:
        handler.close()
    assert len(calls) == 2
    assert path.read_text().strip() == "fresh"
    assert "retry" not in caplog.text
