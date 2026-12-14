"""Configuration loading.

Everything lives in one TOML file (default ~/.config/scribe/config.toml, override
with $SCRIBE_CONFIG). No hardcoded paths anywhere else: the installer writes this
file, and a new machine must come back from it alone.

`~` expands with os.path.expanduser, which reads USERPROFILE on Windows and
HOME elsewhere.

Rule: a key that nothing reads is a bug. Every key in installer/config.template.toml has a
reader here, and a test enforces it.
"""

from __future__ import annotations

import os
import tomllib
from dataclasses import dataclass, field
from pathlib import Path

DEFAULT_CONFIG_PATH = "~/.config/scribe/config.toml"


class ConfigError(Exception):
    pass


@dataclass(frozen=True)
class Config:
    jobs_root: Path
    archive: Path
    vault: Path
    state_dir: Path

    tool_cal: str
    tool_ffmpeg: str
    tool_ffprobe: str

    # The pin for a job that arrives without one (`scribe process` with no
    # --language). Such a job carries language_source "default", and its note
    # carries language_uncertain: true (D-28).
    default_language: str

    # whisper.cpp is the only engine (D-21). The source project's Apple engine
    # (D-17) is not part of this copy.
    whisper_binary: str = "whisper-cli"
    whisper_model: Path = Path(
        "~/AppData/Local/Scribe/models/ggml-large-v3-turbo.bin").expanduser()
    whisper_vad_model: Path = Path(
        "~/AppData/Local/Scribe/models/ggml-silero-v5.1.2.bin").expanduser()
    whisper_threads: int = 8
    # D-21: pinned to 0. whisper.cpp's default carries decoded text across
    # windows, which is the mechanism behind its repetition loops.
    whisper_max_context: int = 0

    # Where raw transcripts land inside the vault. Deliberately "buried"
    # (D-19): the visible layer of the vault is for notes that a later step
    # writes; the verbatim transcript remains the faithful record underneath.
    vault_transcripts_subdir: str = "_scribe/transcripts"

    # Job language code -> BCP 47 locale. The keys are the languages a job may
    # pin: validate refuses any other code, so a value such as "auto" never
    # reaches whisper's -l flag (D-10). The value is the `locale` label in
    # transcript.json.
    locales: dict[str, str] = field(default_factory=dict)

    min_duration_s: float = 30.0
    done_keep_days: int = 3
    recording_state_ttl_s: int = 300
    calendar_slack_s: int = 300

    # Acoustic crosstalk suppression (D-25). Thresholds measured on a call
    # played through speakers; see echo.py for why two signals are required.
    echo_enabled: bool = True
    echo_similarity: float = 0.60      # text: SequenceMatcher ratio to a sys line
    echo_window_s: float = 10.0        # text: how far apart the two may be reported
    echo_min_chars: int = 20           # never judge a short interjection
    echo_solo_ratio: float = 0.30      # audio veto: mic energy while the tap is quiet
    diarize_enabled: bool = True
    diarize_num_speakers: int = 2
    diarize_models_dir: Path = Path("~/AppData/Local/Scribe/models").expanduser()
    # titanet separates the voices of room audio; the eres2net alternative
    # collapsed them to one cluster on the same audio. Measured, not assumed.
    diarize_embedding_model: str = "nemo_en_titanet_small.onnx"

    opus_bitrate: str = "32k"
    retention_audio_days: int = 90

    def __post_init__(self) -> None:
        # The vault can sync to other devices. It must contain only notes.
        vault = self.vault.resolve()
        for directory in [*self.job_dirs(), self.archive, self.state_dir]:
            private = directory.resolve()
            if private.is_relative_to(vault) or vault.is_relative_to(private):
                raise ConfigError("Keep the vault separate from job, archive and state folders.")
        self.transcript_directory()

    def transcript_directory(self, year: str = "") -> Path:
        subdir = Path(self.vault_transcripts_subdir)
        target = self.vault / subdir / year
        if (subdir.is_absolute() or ".." in subdir.parts
                or not target.resolve().is_relative_to(self.vault.resolve())):
            raise ConfigError("Use a relative transcript folder inside the vault.")
        return target

    @property
    def inbox(self) -> Path:
        return self.jobs_root / "inbox"

    @property
    def processing(self) -> Path:
        return self.jobs_root / "processing"

    @property
    def done(self) -> Path:
        return self.jobs_root / "done"

    @property
    def failed(self) -> Path:
        return self.jobs_root / "failed"

    @property
    def tmp(self) -> Path:
        # Same filesystem as inbox/ so rename() into it is atomic.
        return self.jobs_root / ".tmp"

    @property
    def worker_lock(self) -> Path:
        return self.state_dir / "worker.lock"

    @property
    def recording_state(self) -> Path:
        return self.state_dir / "recording.json"

    @property
    def worker_log(self) -> Path:
        return self.state_dir / "worker.log"

    @property
    def engine_name(self) -> str:
        """What lands in transcript.json's `engine` field for forensics (D-17)."""
        return f"whisper.cpp/{self.whisper_model.stem}"

    def locale_for(self, language: str) -> str:
        try:
            return self.locales[language]
        except KeyError:
            raise ConfigError(
                f"no locale mapping for language '{language}' in [transcribe.locales]; "
                f"the language is pinned per job and must be one of {sorted(self.locales)}"
            ) from None

    def job_dirs(self) -> list[Path]:
        return [self.inbox, self.processing, self.done, self.failed, self.tmp]


def _refuse_retired_keys(raw: dict, path: Path) -> None:
    """Fail loudly on keys from the source project that this copy does not read.

    A key that nothing reads is a bug: the user edits it and nothing changes.
    These keys selected the Apple engine (D-17) or fed only it, so a config
    that still sets them expects behaviour that this copy cannot give.
    """
    transcribe = raw.get("transcribe", {})
    tools = raw.get("tools", {})
    paths = raw.get("paths", {})
    retired = []
    if isinstance(transcribe, dict) and "engine" in transcribe:
        retired.append(f"[transcribe].engine = {transcribe['engine']!r} "
                       f"(whisper.cpp is the only engine; nothing reads this key)")
    if isinstance(tools, dict) and "transcribe" in tools:
        retired.append("[tools].transcribe (the Apple engine helper)")
    if isinstance(paths, dict) and "glossary" in paths:
        retired.append("[paths].glossary (only the Apple engine read it; whisper runs "
                       "with --max-context 0, which makes a prompt inert, D-21)")
    if retired:
        raise ConfigError(f"{path} sets keys this pipeline does not read — remove them: "
                          + "; ".join(retired))


def _expand(value: str) -> Path:
    return Path(os.path.expanduser(value))


def config_path() -> Path:
    return _expand(os.environ.get("SCRIBE_CONFIG", DEFAULT_CONFIG_PATH))


def load(path: Path | None = None) -> Config:
    path = path or config_path()
    if not path.exists():
        raise ConfigError(
            f"config not found at {path} — run the installer, or set $SCRIBE_CONFIG"
        )
    with open(path, "rb") as f:
        raw = tomllib.load(f)

    def section(name: str) -> dict:
        value = raw.get(name, {})
        if not isinstance(value, dict):
            raise ConfigError(f"[{name}] must be a table")
        return value

    _refuse_retired_keys(raw, path)
    paths = section("paths")
    tools = section("tools")
    transcribe = section("transcribe")
    whisper = transcribe.get("whisper", {})
    if not isinstance(whisper, dict):
        raise ConfigError("[transcribe.whisper] must be a table")
    worker = section("worker")
    archive = section("archive")
    retention = section("retention")
    diarize = section("diarize")
    echo = section("echo")

    def required_path(key: str) -> Path:
        if key not in paths:
            raise ConfigError(f"missing [paths].{key} in {path}")
        return _expand(paths[key])

    return Config(
        jobs_root=required_path("jobs_root"),
        archive=required_path("archive"),
        vault=required_path("vault"),
        state_dir=_expand(paths.get("state_dir", "~/.local/state/scribe")),
        vault_transcripts_subdir=paths.get("vault_transcripts_subdir", "_scribe/transcripts"),
        tool_cal=tools.get("cal", "scribe-cal"),
        tool_ffmpeg=tools.get("ffmpeg", "ffmpeg"),
        tool_ffprobe=tools.get("ffprobe", "ffprobe"),
        default_language=transcribe.get("default_language", "fr"),
        whisper_binary=str(whisper.get("binary", "whisper-cli")),
        whisper_model=_expand(
            whisper.get("model", "~/AppData/Local/Scribe/models/ggml-large-v3-turbo.bin")),
        whisper_vad_model=_expand(
            whisper.get("vad_model", "~/AppData/Local/Scribe/models/ggml-silero-v5.1.2.bin")),
        whisper_threads=int(whisper.get("threads", 8)),
        whisper_max_context=int(whisper.get("max_context", 0)),
        locales=dict(transcribe.get("locales", {"fr": "fr-FR", "en": "en-US"})),
        min_duration_s=float(worker.get("min_duration_s", 30)),
        done_keep_days=int(worker.get("done_keep_days", 3)),
        recording_state_ttl_s=int(worker.get("recording_state_ttl_s", 300)),
        calendar_slack_s=int(worker.get("calendar_slack_s", 300)),
        opus_bitrate=str(archive.get("opus_bitrate", "32k")),
        retention_audio_days=int(retention.get("audio_days", 90)),
        echo_enabled=bool(echo.get("enabled", True)),
        echo_similarity=float(echo.get("similarity", 0.60)),
        echo_window_s=float(echo.get("window_s", 10.0)),
        echo_min_chars=int(echo.get("min_chars", 20)),
        echo_solo_ratio=float(echo.get("solo_ratio", 0.30)),
        diarize_enabled=bool(diarize.get("enabled", True)),
        diarize_num_speakers=int(diarize.get("num_speakers", 2)),
        diarize_models_dir=_expand(diarize.get("models_dir", "~/AppData/Local/Scribe/models")),
        diarize_embedding_model=str(diarize.get("embedding_model", "nemo_en_titanet_small.onnx")),
    )
