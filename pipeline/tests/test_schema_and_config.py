"""Config loading, the dead-key rule, and the packaged job-meta schema."""

import json
import tomllib
from pathlib import Path

import jsonschema
import pytest
from tests.conftest import make_job

from scribe_pipeline import config as config_mod
from scribe_pipeline import stages
from scribe_pipeline.config import ConfigError

# The ONE config file: installer/config.template.toml. install.ps1 fills the
# placeholders; the tests fill them with the same values that a default install
# gives, but with "~" so that the expansion rules are tested too.
TEMPLATE = Path(__file__).resolve().parents[2] / "installer" / "config.template.toml"
PLACEHOLDERS = {
    "{{VAULT}}": "~/Documents/Obsidian/Scribe",
    "{{INSTALL}}": "~/AppData/Local/Scribe",
    "{{WHISPER_MODEL}}": "ggml-large-v3-turbo.bin",
    "{{THREADS}}": "8",
    "{{LANGUAGE}}": "fr",
}

# Keys that the capture app (C#, src/Scribe.Core/ScribeConfig.cs) reads, not the
# pipeline. tests/Scribe.Core.Tests checks the C# side of this list.
CAPTURE_APP_KEYS = {"tools.scribe", "capture.quick", "capture.blocklist", "capture.heartbeat_s"}


def _render_template(tmp_path_factory=None) -> Path:
    text = TEMPLATE.read_text(encoding="utf-8")
    for placeholder, value in PLACEHOLDERS.items():
        text = text.replace(placeholder, value)
    assert "{{" not in text, "a placeholder in config.template.toml has no test value"
    out = Path(__file__).resolve().parent / ".rendered-config.toml"
    out.write_text(text, encoding="utf-8")
    return out


EXAMPLE = _render_template()

# Tables that config.load copies whole: every key inside them is data (a
# language code), not a setting with its own reader.
CONSUMED_WHOLE = {"transcribe.locales"}


class TestConfig:
    def test_loads_example_config(self, monkeypatch):
        monkeypatch.setenv("SCRIBE_CONFIG", str(EXAMPLE))
        cfg = config_mod.load()
        assert cfg.default_language == "fr"
        assert cfg.locale_for("fr") == "fr-FR"
        assert cfg.retention_audio_days == 90
        assert cfg.inbox.name == "inbox"
        for path in (cfg.jobs_root, cfg.archive, cfg.vault, cfg.state_dir,
                     cfg.whisper_model, cfg.whisper_vad_model, cfg.diarize_models_dir):
            assert "~" not in str(path), path
            assert path.is_absolute(), path

    def test_example_paths_expand_under_the_home_folder(self, monkeypatch):
        """`~` must expand with expanduser, which reads USERPROFILE on Windows."""
        monkeypatch.setenv("SCRIBE_CONFIG", str(EXAMPLE))
        cfg = config_mod.load()
        home = Path("~").expanduser()
        assert cfg.jobs_root == home / "Scribe"
        assert cfg.archive == home / "Scribe" / "archive"
        assert cfg.whisper_model.parent == home / "AppData" / "Local" / "Scribe" / "models"

    def test_every_example_key_is_read(self, monkeypatch):
        """A config key that nothing reads is a bug: the user edits it and
        nothing changes. Record every key config.load reads from the example,
        and require that it reads all of them."""
        seen: set[str] = set()

        class Tracking(dict):
            def __init__(self, data: dict, prefix: str):
                super().__init__({
                    k: Tracking(v, f"{prefix}{k}.") if isinstance(v, dict) else v
                    for k, v in data.items()})
                self._prefix = prefix

            def get(self, key, default=None):
                seen.add(self._prefix + key)
                return super().get(key, default)

            def __getitem__(self, key):
                seen.add(self._prefix + key)
                return super().__getitem__(key)

        real_load = tomllib.load
        monkeypatch.setattr(config_mod.tomllib, "load",
                            lambda f: Tracking(real_load(f), ""))
        config_mod.load(EXAMPLE)

        def leaves(table: dict, prefix: str = ""):
            for key, value in table.items():
                path = prefix + key
                if isinstance(value, dict) and path not in CONSUMED_WHOLE:
                    yield from leaves(value, path + ".")
                else:
                    yield path

        keys = set(leaves(tomllib.loads(EXAMPLE.read_text(encoding="utf-8"))))
        unread = sorted(keys - seen - CAPTURE_APP_KEYS)
        assert unread == [], f"config.template.toml keys that nothing reads: {unread}"
        # The capture-app list must not hide a key that the template no longer has.
        assert CAPTURE_APP_KEYS <= keys

    def test_template_has_no_macos_daemon_keys(self):
        raw = tomllib.loads(EXAMPLE.read_text(encoding="utf-8"))
        assert "families" not in raw.get("capture", {})
        assert "engine" not in raw["transcribe"]
        assert "transcribe" not in raw["tools"]
        assert "glossary" not in raw["paths"]

    def test_missing_config_is_a_clear_error(self, monkeypatch, tmp_path):
        monkeypatch.setenv("SCRIBE_CONFIG", str(tmp_path / "nope.toml"))
        with pytest.raises(ConfigError, match="installer"):
            config_mod.load()

    def test_missing_required_path_is_a_clear_error(self, monkeypatch, tmp_path):
        broken = tmp_path / "broken.toml"
        broken.write_text('[paths]\njobs_root = "~/Scribe"\n')  # no archive/vault
        monkeypatch.setenv("SCRIBE_CONFIG", str(broken))
        with pytest.raises(ConfigError, match=r"\[paths\]\.archive"):
            config_mod.load()

    def test_unmapped_locale_raises(self, cfg):
        with pytest.raises(ConfigError, match="no locale mapping"):
            cfg.locale_for("de")


class TestCalendarHelperAbsent:
    """The calendar helper is optional. A missing binary, a crash, or output
    that is not JSON must give an untitled note, never a failed job."""

    def _minimal_config(self, tmp_path: Path, cal: str):
        path = tmp_path / "config.toml"
        path.write_text(
            "[paths]\n"
            f'jobs_root = {json.dumps(str(tmp_path / "jobs"))}\n'
            f'archive = {json.dumps(str(tmp_path / "archive"))}\n'
            f'vault = {json.dumps(str(tmp_path / "vault"))}\n'
            f'state_dir = {json.dumps(str(tmp_path / "state"))}\n'
            "[tools]\n"
            f"cal = {json.dumps(cal)}\n", encoding="utf-8")
        cfg = config_mod.load(path)
        for directory in cfg.job_dirs():
            directory.mkdir(parents=True, exist_ok=True)
        return cfg

    def test_absent_binary_gives_an_untitled_note(self, tmp_path):
        """Runs the real subprocess path: nothing is stubbed."""
        cfg = self._minimal_config(tmp_path, str(tmp_path / "no-such-calendar-helper"))
        job = make_job(cfg)
        job.work.mkdir()
        result = stages.enrich(cfg, job)
        assert result == {"source": "scribe-cal", "matched": False}
        assert json.loads((job.work / "calendar.json").read_text(encoding="utf-8")) == {
            "calendar": None}

        (job.work / "merged.json").write_text(json.dumps({"segments": []}), encoding="utf-8")
        job.mark_stage("transcribe", language="fr", locale="fr-FR", engine="whisper.cpp/x")
        assert stages.render(cfg, job)["note_name"].endswith("-untitled.md")

    @pytest.mark.parametrize("stdout", ["not json", "[]", '{"events": [{"title": "x"}]}'])
    def test_unusable_output_gives_an_untitled_note(self, tmp_path, monkeypatch, stdout):
        cfg = self._minimal_config(tmp_path, "scribe-cal")

        class Proc:
            pass
        Proc.stdout = stdout
        monkeypatch.setattr(stages, "run", lambda *a, **k: Proc())
        job = make_job(cfg)
        job.work.mkdir()
        assert stages.enrich(cfg, job)["matched"] is False
        assert json.loads((job.work / "calendar.json").read_text(encoding="utf-8")) == {
            "calendar": None}


class TestSchema:
    def test_packaged_schema_is_a_valid_json_schema(self):
        jsonschema.Draft202012Validator.check_schema(stages._load_schema())

    def test_schema_version_stays_1(self):
        """The Windows additions are optional or a new enum value: every v1 job
        still validates, so there is no reason to bump."""
        assert stages._load_schema()["properties"]["schema_version"]["const"] == 1
