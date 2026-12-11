"""The language pin (D-10) and the uncertain-default mark (D-28).

This pipeline has no language detector: the source project's detector probed
with its Apple engine (D-20), which this copy removes. So the pin is whatever
meta.json says, a default pin is marked on the note, and nothing ever lets
whisper choose the language.
"""

import json

import pytest
from tests.conftest import make_job

from scribe_pipeline import stages
from scribe_pipeline.render import render_note
from scribe_pipeline.stages import StageError


class TestTimeSource:
    def test_render_surfaces_non_exact_time_source(self, cfg):
        job = make_job(cfg, meta_overrides={"time_source": "derived-from-mtime"})
        _, text = render_note(cfg, job, job.meta(), [], None)
        assert "time_source: derived-from-mtime" in text

    def test_render_omits_exact_time_source(self, cfg):
        job = make_job(cfg, meta_overrides={"time_source": "exact"})
        _, text = render_note(cfg, job, job.meta(), [], None)
        assert "time_source" not in text


class TestPin:
    def _run_transcribe(self, cfg, job, monkeypatch):
        seen = []

        def fake_engine(cfg, audio, *, language, locale, out, **kwargs):
            seen.append((language, locale))
            result = {"engine": "stub", "segments": [], "elapsed_s": 0.0}
            out.write_text(json.dumps(result), encoding="utf-8")
            return result

        monkeypatch.setattr(stages.engines, "transcribe_track", fake_engine)
        result = stages.transcribe(cfg, job)
        job.mark_stage("transcribe", **result)
        return seen, result

    def _note(self, cfg, job):
        (job.work / "merged.json").write_text(json.dumps({"segments": []}), encoding="utf-8")
        (job.work / "calendar.json").write_text(json.dumps({"calendar": None}),
                                                encoding="utf-8")
        stages.render(cfg, job)
        return (job.work / "note.md").read_text(encoding="utf-8")

    def test_every_track_is_transcribed_in_the_meta_language(self, cfg, monkeypatch):
        job = make_job(cfg, meta_overrides={"language": "en", "language_source": "user"})
        seen, result = self._run_transcribe(cfg, job, monkeypatch)
        assert seen == [("en", "en-US"), ("en", "en-US")]
        assert result["language"] == "en"

    def test_default_pin_stands_and_is_marked_on_the_note(self, cfg, monkeypatch):
        job = make_job(cfg, meta_overrides={"language_source": "default"})
        seen, _ = self._run_transcribe(cfg, job, monkeypatch)
        assert {language for language, _ in seen} == {"fr"}
        assert job.meta()["language_source"] == "default"   # meta untouched
        assert "language_uncertain: true" in self._note(cfg, job)

    @pytest.mark.parametrize("language_source", ["user", "detected", None])
    def test_a_chosen_pin_is_not_marked(self, cfg, monkeypatch, language_source):
        overrides = {"language_source": language_source} if language_source else {}
        job = make_job(cfg, meta_overrides=overrides)
        self._run_transcribe(cfg, job, monkeypatch)
        assert "language_uncertain" not in self._note(cfg, job)

    @pytest.mark.parametrize("language", ["auto", "de", ""])
    def test_validate_refuses_a_language_outside_the_config(self, cfg, language):
        """Only a configured code reaches whisper's -l flag. "auto" would make
        whisper detect the language itself (D-10)."""
        job = make_job(cfg, meta_overrides={"language": language})
        with pytest.raises(StageError, match="locale mapping"):
            stages.validate(cfg, job)


class TestManualEnqueue:
    def test_no_language_pins_the_configured_default(self, cfg, tmp_path, monkeypatch):
        from scribe_pipeline import enqueue as enqueue_mod

        audio = tmp_path / "talk.wav"
        audio.write_bytes(b"RIFF fake")
        monkeypatch.setattr(enqueue_mod, "ffprobe_duration_s", lambda tool, path: 120.0)
        job_id = enqueue_mod.enqueue(cfg, single=audio)
        meta = json.loads((cfg.inbox / job_id / "meta.json").read_text(encoding="utf-8"))
        assert meta["language"] == cfg.default_language
        assert meta["language_source"] == "default"

    def test_an_explicit_language_is_a_user_pin(self, cfg, tmp_path, monkeypatch):
        from scribe_pipeline import enqueue as enqueue_mod

        audio = tmp_path / "talk.wav"
        audio.write_bytes(b"RIFF fake")
        monkeypatch.setattr(enqueue_mod, "ffprobe_duration_s", lambda tool, path: 120.0)
        job_id = enqueue_mod.enqueue(cfg, single=audio, language="en")
        meta = json.loads((cfg.inbox / job_id / "meta.json").read_text(encoding="utf-8"))
        assert (meta["language"], meta["language_source"]) == ("en", "user")

    def test_an_unmapped_language_is_refused(self, cfg, tmp_path, monkeypatch):
        from scribe_pipeline import enqueue as enqueue_mod

        audio = tmp_path / "talk.wav"
        audio.write_bytes(b"RIFF fake")
        monkeypatch.setattr(enqueue_mod, "ffprobe_duration_s", lambda tool, path: 120.0)
        with pytest.raises(ValueError, match="no locale mapping"):
            enqueue_mod.enqueue(cfg, single=audio, language="auto")
        assert list(cfg.inbox.iterdir()) == []
