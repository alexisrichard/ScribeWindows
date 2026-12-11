"""The job contract that a capture app writes, checked from the pipeline side.

The Windows capture app (C#) writes meta.json with `"source": "windows"`. These
tests pin what the pipeline accepts and how it treats such a job. The capture
app needs its own tests that its output matches `windows_meta()` below.
"""

import json

import jsonschema
import pytest
from tests.conftest import make_job

from scribe_pipeline import stages
from scribe_pipeline.stages import _load_schema


def windows_meta(**overrides):
    """A dual-track meta.json as the Windows capture app writes it."""
    meta = {
        "schema_version": 1,
        "job_id": "2026-08-14T093012Z-a1b2c3",
        "source": "windows",
        "started_at": "2026-08-14T09:30:12Z",
        "ended_at": "2026-08-14T10:17:03Z",
        "time_source": "exact",
        "tracks": [
            {"file": "mic.wav", "role": "mic", "sample_rate": 48000, "channels": 1,
             "sha256": "a" * 64},
            {"file": "sys.wav", "role": "sys", "sample_rate": 48000, "channels": 2,
             "sha256": "b" * 64},
        ],
        "language": "fr",
        "language_source": "default",
        "trigger_app": "Microsoft Teams",
        "process_name": "ms-teams.exe",
    }
    meta.update(overrides)
    return meta


def in_person_meta(**overrides):
    """An in-person recording: one microphone track, no captured app."""
    meta = windows_meta(
        tracks=[{"file": "audio.wav", "role": "single", "sample_rate": 48000,
                 "channels": 1, "sha256": "c" * 64}])
    del meta["trigger_app"]
    del meta["process_name"]
    meta.update(overrides)
    return meta


class TestWindowsMetaValidates:
    def test_live_capture_meta(self):
        jsonschema.validate(windows_meta(), _load_schema())

    def test_process_name_is_optional(self):
        meta = windows_meta()
        del meta["process_name"]
        jsonschema.validate(meta, _load_schema())

    def test_process_name_must_be_a_string(self):
        with pytest.raises(jsonschema.ValidationError):
            jsonschema.validate(windows_meta(process_name=42), _load_schema())

    def test_recovered_capture_meta(self):
        jsonschema.validate(
            windows_meta(time_source="derived-from-mtime",
                         notes="finalized after capture app crash"),
            _load_schema())

    def test_with_calendar_match(self):
        jsonschema.validate(
            windows_meta(calendar={"event_id": "x", "title": "Weekly sync",
                                   "organiser": "Alice Exemple",
                                   "attendees": ["Alice Exemple", "Benoît Exemple"]}),
            _load_schema())

    def test_with_ambiguous_calendar_candidates(self):
        jsonschema.validate(
            windows_meta(calendar={"candidates": [{"event_id": "a"}, {"event_id": "b"}]}),
            _load_schema())

    def test_in_person_capture_meta(self):
        jsonschema.validate(in_person_meta(), _load_schema())

    def test_mac_meta_still_validates(self):
        """The change is additive: a v1 job from the macOS capture app stays valid."""
        meta = windows_meta(source="mac", bundle_id="com.example.app")
        del meta["process_name"]
        jsonschema.validate(meta, _load_schema())

    def test_unknown_key_is_still_refused(self):
        with pytest.raises(jsonschema.ValidationError):
            jsonschema.validate(windows_meta(process_id=1234), _load_schema())


class TestWindowsJobRuns:
    def test_validate_accepts_a_windows_job(self, cfg):
        job = make_job(cfg)
        assert job.meta()["source"] == "windows"
        assert stages.validate(cfg, job) == {"tracks": ["mic", "sys"]}

    def test_render_writes_source_windows_to_the_note_and_transcript(self, cfg):
        job = make_job(cfg)
        job.work.mkdir()
        (job.work / "merged.json").write_text(json.dumps({"segments": [
            {"role": "sys", "label": "Them", "start": 1.0, "end": 2.0,
             "text": "Bonjour.", "words": []}]}), encoding="utf-8")
        (job.work / "calendar.json").write_text(json.dumps({"calendar": None}),
                                                encoding="utf-8")
        job.mark_stage("transcribe", language="fr", locale="fr-FR",
                       engine="whisper.cpp/ggml-large-v3-turbo")

        stages.render(cfg, job)
        note = (job.work / "note.md").read_text(encoding="utf-8")
        assert "source: windows" in note
        assert 'trigger_app: "Microsoft Teams"' in note
        assert "[00:00:01] **Them:** Bonjour." in note
        transcript = json.loads((job.work / "transcript.json").read_text(encoding="utf-8"))
        assert transcript["source"] == "windows"


class TestInPersonJobReachesDiarization:
    """Invariant: a one-track job carries role "single", never "mic".

    `stages.diarize` gates on `roles == ["single"]` exactly. A lone "mic" track
    validates, archives and publishes, and is silently never diarized: every
    speaker in the room collapses under the label "Me". These tests pin the
    gate from the pipeline side; the capture app must test that it writes
    "single".
    """

    def _job(self, cfg, role):
        job = make_job(cfg, meta_overrides={
            "tracks": [{"file": "mic.wav", "role": role}]})
        job.work.mkdir()
        return job

    def test_single_role_reaches_the_diarizer(self, cfg, monkeypatch):
        job = self._job(cfg, "single")
        (job.work / "transcript-single.json").write_text(json.dumps({
            "engine": "whisper.cpp/test", "locale": "fr-FR", "audio_duration_s": 30.0,
            "elapsed_s": 1.0, "segments": [
                {"start": 1.0, "end": 2.0, "text": "Bonjour.", "words": []}]}),
            encoding="utf-8")
        called = []
        monkeypatch.setattr("scribe_pipeline.diarize.run_diarization",
                            lambda cfg, audio, spans, n: called.append(spans) or
                            [{"start": 1.0, "end": 2.0, "speaker": "S1"}])
        assert stages.diarize(cfg, job) == {"turns": 1, "num_speakers": 2}
        assert called == [[(1.0, 2.0)]]

    def test_a_lone_mic_role_is_refused_by_validate(self, cfg):
        """The trap: past validate, such a job would publish with every voice
        labelled "Me". validate sends it to failed/, where a human looks."""
        job = self._job(cfg, "mic")
        jsonschema.validate(job.meta(), _load_schema())   # the schema alone accepts it
        with pytest.raises(stages.StageError, match="track roles"):
            stages.validate(cfg, job)

    @pytest.mark.parametrize("roles", [["sys"], ["mic", "single"], ["sys", "single"]])
    def test_other_role_sets_are_refused(self, cfg, roles):
        job = make_job(cfg, meta_overrides={
            "tracks": [{"file": f"{r}.wav", "role": r} for r in roles]})
        for r in roles:
            (job.path / f"{r}.wav").write_bytes(b"RIFF fake audio")
        with pytest.raises(stages.StageError, match="track roles"):
            stages.validate(cfg, job)

    def test_single_role_passes_validate(self, cfg):
        job = self._job(cfg, "single")
        assert stages.validate(cfg, job) == {"tracks": ["single"]}
