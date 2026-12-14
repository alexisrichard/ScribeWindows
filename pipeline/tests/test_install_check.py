"""Use the shipped TOML template and inert files. No system install required."""

from pathlib import Path
import re
import tomllib

import pytest

from scribe_pipeline.config import ConfigError
from scribe_pipeline.install_check import LAYOUT, MODELS, check_install


def write_config(base, install, model):
    template = Path(__file__).resolve().parents[2] / "installer/config.template.toml"
    content = (template.read_text(encoding="utf-8")
               .replace("{{INSTALL}}", install.as_posix())
               .replace("{{VAULT}}", (base / "my notes").as_posix())
               .replace("{{WHISPER_MODEL}}", model)
               .replace("{{LANGUAGE}}", "en").replace("{{THREADS}}", "5"))
    for name in ("jobs_root", "archive", "state_dir"):
        content = re.sub(rf'(?m)^{name}\s*=\s*"[^"]+"', f'{name} = "{(base / name).as_posix()}"', content)
    path = base / "config.toml"
    path.write_bytes(content.replace("\n", "\r\n").encode("utf-8"))
    return path


def populate(root, model):
    for relative in [*LAYOUT.values(), "models/" + model, "models/nemo_en_titanet_small.onnx"]:
        if relative == "models":
            continue
        file = root / relative
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_bytes(b"fixture")


def test_move_and_switch_model_are_explicit_and_preserve_custom_settings(tmp_path):
    old = tmp_path / "old"
    root = tmp_path / "new location"
    path = write_config(tmp_path, old, MODELS[1])
    populate(root, MODELS[0])
    custom = tmp_path / "custom ffmpeg.exe"
    custom.write_bytes(b"custom")
    original = path.read_bytes().replace((old / "bin/ffmpeg/ffmpeg.exe").as_posix().encode(),
                                         custom.as_posix().encode())
    path.write_bytes(original)
    with pytest.raises(ConfigError, match="MigrateConfig"):
        check_install(path, root, MODELS[0])
    assert path.read_bytes() == original
    check_install(path, root, MODELS[0], migrate=True)
    backup, = tmp_path.glob("config.toml.*.bak")
    assert backup.read_bytes() == original
    updated = path.read_bytes()
    assert b"\r\n" in updated and b"# D-11" in updated
    data = tomllib.loads(updated.decode())
    assert data["paths"] == tomllib.loads(original.decode())["paths"]
    assert data["transcribe"]["default_language"] == "en"
    assert data["transcribe"]["whisper"]["threads"] == 5
    assert data["tools"]["ffmpeg"] == custom.as_posix()
    assert data["transcribe"]["whisper"]["model"] == (root / "models" / MODELS[0]).as_posix()
    check_install(path, root, MODELS[0])
    assert path.read_bytes() == updated


def test_same_install_dir_model_change_is_detected(tmp_path):
    path = write_config(tmp_path, tmp_path, MODELS[1])
    populate(tmp_path, MODELS[0])
    populate(tmp_path, MODELS[1])
    with pytest.raises(ConfigError, match="whisper.model"):
        check_install(path, tmp_path, MODELS[0])
    check_install(path, tmp_path, MODELS[0], migrate=True)
    assert MODELS[1] not in path.read_text(encoding="utf-8")


@pytest.mark.parametrize("relative", [
    "bin/ffmpeg/ffprobe.exe", "bin/ffmpeg/ffmpeg.exe", "venv/Scripts/scribe.exe",
    "bin/whisper/whisper-cli.exe", "models/" + MODELS[0], "models/ggml-silero-v5.1.2.bin",
    "models/nemo_en_titanet_small.onnx",
])
def test_broken_install_preserves_config(tmp_path, relative):
    root = tmp_path / "new"
    path = write_config(tmp_path, tmp_path / "old", MODELS[0])
    original = path.read_bytes()
    populate(root, MODELS[0])
    (root / relative).unlink()
    with pytest.raises(ConfigError, match="Missing or empty"):
        check_install(path, root, MODELS[0], migrate=True)
    assert path.read_bytes() == original
    assert not list(tmp_path.glob("*.bak"))


@pytest.mark.parametrize("move", [True, False])
def test_preflight_checks_approval_before_any_download(tmp_path, move, capsys):
    root = tmp_path / "new location"
    path = write_config(tmp_path, tmp_path / "old" if move else root, MODELS[1])
    original = path.read_bytes()
    with pytest.raises(ConfigError, match="whisper.model.*MigrateConfig"):
        check_install(path, root, MODELS[0], plan_only=True)
    check_install(path, root, MODELS[0], migrate=True, plan_only=True)
    assert ("tools.scribe" in capsys.readouterr().out) == move
    assert path.read_bytes() == original
    assert list(tmp_path.iterdir()) == [path]
    with pytest.raises(ConfigError, match="Missing or empty"):
        check_install(path, root, MODELS[0], migrate=True)
    assert path.read_bytes() == original
    assert list(tmp_path.iterdir()) == [path]


def test_preflight_accepts_repair_and_rejects_malformed_config(tmp_path):
    path = write_config(tmp_path, tmp_path, MODELS[0])
    check_install(path, tmp_path, MODELS[0], plan_only=True)
    with pytest.raises(ConfigError, match="Missing or empty"):
        check_install(path, tmp_path, MODELS[0])
    path.write_text("[tools", encoding="utf-8")
    with pytest.raises(tomllib.TOMLDecodeError):
        check_install(path, tmp_path, MODELS[0], plan_only=True)
