"""whisper.cpp adapter and the repetition tripwire (D-21)."""

from __future__ import annotations

import json
from pathlib import Path

import pytest

from scribe_pipeline import engines, quality, stages
from scribe_pipeline.config import Config, ConfigError, load
from scribe_pipeline.util import ToolError

from .conftest import make_job


def whisper_segment(text: str, start_ms: int, tokens: list[tuple[str, int, int, float]]) -> dict:
    return {
        "offsets": {"from": start_ms, "to": start_ms + 1000},
        "text": text,
        "tokens": [
            {"text": t, "offsets": {"from": a, "to": b}, "p": p, "id": 1, "t_dtw": -1}
            for t, a, b, p in tokens
        ],
    }


# --- token -> word assembly ---------------------------------------------------

def test_subword_tokens_join_into_one_word():
    """'porte' + 'feuille' is one word; a leading space opens the next."""
    raw = {"transcription": [whisper_segment(
        " le portefeuille", 1000,
        [(" le", 1000, 1400, 0.99), (" porte", 1400, 1700, 0.90), ("feuille", 1700, 2000, 0.80)],
    )]}
    result = engines._from_whisper_json(raw, engine="e", locale="fr-FR",
                                        audio_duration_s=10, elapsed_s=1)
    words = result["segments"][0]["words"]
    assert [w["text"] for w in words] == ["le", "portefeuille"]
    assert words[1]["start"] == 1.4 and words[1]["end"] == 2.0
    assert words[1]["confidence"] == pytest.approx(0.85)


def test_special_tokens_are_dropped():
    """whisper emits [_TT_455] and friends in the token stream; they are markup."""
    raw = {"transcription": [whisper_segment(
        " bonjour", 0,
        [(" bonjour", 0, 500, 0.99), ("[_TT_455]", 500, 500, 0.2), ("<|endoftext|>", 500, 500, 0.1)],
    )]}
    result = engines._from_whisper_json(raw, engine="e", locale="fr-FR",
                                        audio_duration_s=10, elapsed_s=1)
    assert [w["text"] for w in result["segments"][0]["words"]] == ["bonjour"]


def test_noise_only_segments_are_dropped():
    """'[BLANK_AUDIO]' must never reach a meeting note."""
    raw = {"transcription": [
        whisper_segment("[BLANK_AUDIO]", 0, []),
        whisper_segment(" du vrai texte ici", 1000, [(" du", 1000, 1200, 0.9)]),
    ]}
    result = engines._from_whisper_json(raw, engine="e", locale="fr-FR",
                                        audio_duration_s=10, elapsed_s=1)
    assert len(result["segments"]) == 1
    assert result["segments"][0]["text"] == "du vrai texte ici"


def test_word_timestamps_are_monotonic():
    """merge() reads words[0].start and words[-1].end; a backwards pair would
    produce a segment that ends before it begins."""
    raw = {"transcription": [whisper_segment(
        " un deux", 5000,
        [(" un", 5000, 5200, 0.9), (" deux", 4800, 4700, 0.9)],   # whisper does this
    )]}
    result = engines._from_whisper_json(raw, engine="e", locale="fr-FR",
                                        audio_duration_s=10, elapsed_s=1)
    words = result["segments"][0]["words"]
    assert words[1]["start"] >= words[0]["start"]
    assert words[1]["end"] >= words[1]["start"]


def test_vad_token_offsets_are_moved_onto_the_segment_clock():
    """The bug the first cut of D-21 shipped, pinned against REAL whisper output.

    whisper.cpp --vad remaps segment offsets back to file time but leaves token
    offsets in VAD-filtered time. The fixture is genuine `whisper-cli --vad`
    output on 40 s of digital silence followed by real speech: the segment says
    40030 ms, its own first token says 60 ms. Believing the token drifts every
    word stamp by the removed silence — and it reads perfectly while doing it.

    Hand-built token JSON cannot catch this, which is exactly why the first
    version of this test asserted the corrupted value was correct.
    """
    raw = json.loads((Path(__file__).parent / "fixtures" / "whisper-vad-offset.json").read_text(encoding="utf-8"))
    result = engines._from_whisper_json(raw, engine="e", locale="fr-FR",
                                        audio_duration_s=80.0, elapsed_s=1)
    first = result["segments"][0]
    assert first["start"] == pytest.approx(40.03)          # speech really starts at 40 s
    assert first["words"][0]["start"] == pytest.approx(first["start"], abs=0.05)
    for segment in result["segments"]:
        for word in segment["words"]:
            assert segment["start"] <= word["start"] <= word["end"] <= segment["end"], word


def test_no_word_precedes_its_segment_or_runs_backwards():
    """merge() sorts on word times across tracks (D-13); each track has its own
    VAD, so a drifting clock scrambles Me/Them order with no error anywhere."""
    raw = json.loads((Path(__file__).parent / "fixtures" / "whisper-vad-offset.json").read_text(encoding="utf-8"))
    result = engines._from_whisper_json(raw, engine="e", locale="fr-FR",
                                        audio_duration_s=80.0, elapsed_s=1)
    for segment in result["segments"]:
        starts = [w["start"] for w in segment["words"]]
        assert starts == sorted(starts)
        sentences = stages._split_sentences(segment)
        for sentence in sentences:
            assert sentence["start"] >= segment["start"] - 1e-9
            assert sentence["end"] <= segment["end"] + 1e-9


def test_a_zero_duration_token_makes_an_empty_sentence_span():
    """The live producer behind diarize's empty-span guard — no clamp involved.

    whisper stamps tokens at a segment's start with zero duration (D-21). When
    such a token is a whole sentence, which in French takes one word ("Oui."),
    `_split_sentences` emits a span with start == end. diarize would widen that
    forward by MIN_WINDOW_S into whoever speaks next and label the line from
    their voice, so it skips it instead. Unobserved on real meetings, but this
    reaches it on today's engine rather than a hypothetical upgrade.
    """
    raw = {"transcription": [whisper_segment(
        " Oui. On y va.", 10000,
        [(" Oui.", 0, 0, 0.9), (" On", 0, 300, 0.9), (" y", 300, 500, 0.9),
         (" va.", 500, 900, 0.9)],
    )]}
    segment = engines._from_whisper_json(raw, engine="e", locale="fr-FR",
                                         audio_duration_s=20, elapsed_s=1)["segments"][0]
    spans = [(s["start"], s["end"]) for s in stages._split_sentences(segment)]
    # Every word is inside the segment, so the clamp never fires here.
    assert all(segment["start"] <= w["start"] <= w["end"] < segment["end"]
               for w in segment["words"])
    assert spans == [(10.0, 10.0), pytest.approx((10.0, 10.9))]


def test_shift_is_a_noop_if_whisper_ever_fixes_token_offsets():
    """Forward-compatibility: if upstream starts remapping tokens too, the shift
    goes to ~0 rather than corrupting correct stamps."""
    raw = {"transcription": [whisper_segment(
        " déjà correct", 40030,
        [(" déjà", 40030, 40300, 0.9), (" correct", 40300, 40800, 0.9)],
    )]}
    segment = engines._from_whisper_json(raw, engine="e", locale="fr-FR",
                                         audio_duration_s=80, elapsed_s=1)["segments"][0]
    assert segment["words"][0]["start"] == pytest.approx(40.03)
    assert segment["words"][1]["start"] == pytest.approx(40.30)


def test_output_matches_the_engine_independent_schema():
    """Both engines feed the same merge()/render(); the shape is the contract."""
    raw = {"transcription": [whisper_segment(" bonjour", 0, [(" bonjour", 0, 500, 0.9)])]}
    result = engines._from_whisper_json(raw, engine="whisper.cpp/ggml-large-v3-turbo",
                                        locale="fr-FR", audio_duration_s=42.0, elapsed_s=3.5)
    required = {"engine", "locale", "audio_duration_s", "elapsed_s", "segments"}
    optional = {"artifacts_dropped"}          # forensics; no consumer may depend on it
    assert required <= set(result)
    assert set(result) - required <= optional, "new key in the cross-engine contract"
    assert set(result["segments"][0]) == {"start", "end", "text", "words"}
    assert set(result["segments"][0]["words"][0]) == {"text", "start", "end", "confidence"}


def test_sentence_split_consumes_whisper_words():
    """The real coupling: merge() joins word texts with spaces, so a leading
    space left on a token would double-space the rendered line."""
    raw = {"transcription": [whisper_segment(
        " Bonjour Marie. Ça va", 0,
        [(" Bonjour", 0, 400, 0.9), (" Marie.", 400, 800, 0.9),
         (" Ça", 900, 1100, 0.9), (" va", 1100, 1300, 0.9)],
    )]}
    segment = engines._from_whisper_json(raw, engine="e", locale="fr-FR",
                                         audio_duration_s=10, elapsed_s=1)["segments"][0]
    sentences = stages._split_sentences(segment)
    assert [s["text"] for s in sentences] == ["Bonjour Marie.", "Ça va"]


def test_whisper_word_clock_decides_which_audio_diarization_embeds(cfg: Config, monkeypatch):
    """The seam the D-21 merge created, which neither test file crossed.

    `_shift_into_segment` no longer only fixes what the note displays. diarize
    derives its spans from word stamps via `_split_sentences`, and
    `run_diarization` slices the waveform at exactly those spans — so the token
    time-base now selects *which audio gets embedded for speaker identity*.

    On this fixture the corrected spans sit at 40 s and 46 s. Believing the raw
    token clock would send the embedder to 0.06 s and 6.08 s, inside the 40 s
    of silence the VAD removed. The transcript text would be byte-identical and
    every speaker label drawn from the wrong audio, with nothing failing.
    """
    raw = json.loads((Path(__file__).parent / "fixtures" / "whisper-vad-offset.json").read_text(encoding="utf-8"))
    # Read before the adapter consumes `raw`: this pins that the fixture still
    # carries the offset, so a swap for clean output cannot quietly defang the
    # assertions below.
    token_clock = [item["tokens"][0]["offsets"]["from"] / 1000.0
                   for item in raw["transcription"]]
    assert token_clock == [0.06, 6.08], "fixture no longer exercises the offset"

    transcript = engines._from_whisper_json(
        raw, engine="whisper.cpp/ggml-large-v3-turbo", locale="fr-FR",
        audio_duration_s=80.0, elapsed_s=1.0)

    job = make_job(cfg, meta_overrides={
        "source": "usb", "num_speakers": 2,
        "tracks": [{"file": "mic.wav", "role": "single"}]})
    job.work.mkdir(parents=True, exist_ok=True)
    (job.work / "transcript-single.json").write_text(json.dumps(transcript))

    seen = {}

    def fake_engine(cfg, audio, spans, num_speakers):
        seen["spans"] = spans
        return [{"start": a, "end": b, "speaker": "S1"} for a, b in spans]

    monkeypatch.setattr("scribe_pipeline.diarize.run_diarization", fake_engine)
    assert stages.diarize(cfg, job)["turns"] == 2

    # Both ends matter: the starts survive an unshifted clock (they are the
    # segment offsets, already file time in the JSON) but the ends do not, so
    # this is what fails if the shift is ever dropped while the clamp stays.
    assert seen["spans"] == [pytest.approx((40.03, 40.65)), pytest.approx((46.40, 47.81))]


def test_known_subtitle_boilerplate_is_dropped():
    """Real captured output: 40 s of digital silence, whisper writes the
    Radio-Canada credit twice. Fixture is genuine whisper output, not invented."""
    raw = json.loads(
        (Path(__file__).parent / "fixtures" / "whisper-silence-hallucination.json").read_text(encoding="utf-8"))
    assert [t["text"].strip() for t in raw["transcription"]] == [
        "Sous-titrage Société Radio-Canada"] * 2          # what the model actually wrote
    result = engines._from_whisper_json(raw, engine="e", locale="fr-FR",
                                        audio_duration_s=40.0, elapsed_s=1)
    assert result["segments"] == []
    assert result["artifacts_dropped"] == 2


@pytest.mark.parametrize("text", [
    "Sous-titrage Société Radio-Canada",
    "Sous-titrage : Société Radio-Canada.",
    "SOUS-TITRAGE SOCIÉTÉ RADIO-CANADA",
    "Sous-titrage Société Radio-Canada Sous-titrage Société Radio-Canada",
    "Sous-titres réalisés par la communauté d'Amara.org",
    "Amara.org",
    "Merci d'avoir regardé cette vidéo !",
])
def test_artifact_variants_are_recognised(text):
    assert engines._is_artifact_line(text)


@pytest.mark.parametrize("text", [
    "Merci beaucoup à tous, bonne journée.",
    "Merci d'avoir pris le temps, on se rappelle demain.",
    "On a parlé du sous-titrage pour la vidéo corporate.",
    "Radio-Canada a publié une étude là-dessus.",
    # The one that matters: the filter drops whole segments, never edits a line.
    "Merci d'avoir regardé cette vidéo, mais revenons au budget.",
    "",
])
def test_real_speech_is_never_dropped(text):
    assert not engines._is_artifact_line(text)


# --- repetition tripwire ------------------------------------------------------

def loop_segments(text: str, times: int, seconds: float) -> list[dict]:
    return [{"start": i * seconds, "end": (i + 1) * seconds, "text": text, "words": []}
            for i in range(times)]


def test_repetition_detects_the_measured_large_v3_loop():
    """45x one sentence over 1231 s of a 3200 s meeting: the shape of a measured loop."""
    segments = loop_segments("une phrase de test qui tourne en boucle ici", 45, 27.4)
    finding = quality.find_repetition(segments, audio_duration_s=3200)
    assert finding is not None
    assert finding["repeats"] == 45
    assert "looped" in quality.describe(finding)


def test_repetition_passes_the_measured_clean_turbo_run():
    """A short line repeated 3x covering 1 s is normal speech, not a loop."""
    segments = loop_segments("il n'y a pas de souci,", 3, 0.33)
    segments += [{"start": 10 + i, "end": 11 + i, "text": f"phrase unique {i}", "words": []}
                 for i in range(200)]
    assert quality.find_repetition(segments, audio_duration_s=3237) is None


def test_repetition_catches_short_line_floods():
    """The canonical French Whisper hallucination is three words long, so a
    word-count rule cannot see it. 'Merci.' loops are the same shape."""
    subs = loop_segments("Sous-titrage Société Radio-Canada", 200, 8.0)
    finding = quality.find_repetition(subs, audio_duration_s=1700)
    assert finding is not None and finding["rule"] == "flood"
    merci = quality.find_repetition(loop_segments("Merci.", 400, 0.3), audio_duration_s=1700)
    assert merci is not None and merci["rule"] == "flood"


def test_flood_needs_span_not_just_count_real_french_discourse_markers():
    """Under turbo, a French discourse marker such as "Donc," can appear a few
    dozen times as its own segment, over a few seconds. Count alone puts a clean
    meeting ONE occurrence from failed/. Span is what separates real speech
    (12 s at worst) from a loop (1231 s)."""
    donc = loop_segments("Donc,", 30, 0.21)            # 30 repeats, 6.3 s total
    assert quality.find_repetition(donc, audio_duration_s=3200) is None
    # same count, real time occupied -> a loop
    loop = loop_segments("Donc,", 30, 3.0)             # 90 s
    finding = quality.find_repetition(loop, audio_duration_s=3237)
    assert finding is not None and finding["rule"] == "flood"


def test_repetition_allows_genuine_backchannel_in_a_short_job():
    """A two-minute job with three real repeats must not be routed to failed/ —
    min_duration_s is 30 s, so short jobs are in scope."""
    assert quality.find_repetition(
        loop_segments("oui oui oui tout à fait", 3, 3.0), audio_duration_s=120) is None


def test_repetition_allows_a_common_line_recurring_across_a_long_meeting():
    segments = loop_segments("D'accord.", 12, 1.0)
    segments += [{"start": 50 + i, "end": 51 + i, "text": f"phrase {i}", "words": []}
                 for i in range(400)]
    assert quality.find_repetition(segments, audio_duration_s=3237) is None


def test_count_rule_fails_a_substantial_loop_that_occupies_a_minute():
    """Below the flood count, a ≥5-word line ×8 still fails once it holds real time."""
    segments = loop_segments("la même phrase encore et encore", 10, 8.0)   # 80 s
    finding = quality.find_repetition(segments, audio_duration_s=3200)
    assert finding is not None and finding["rule"] == "count"
    assert finding["worst_line_span_s"] == 80.0


def test_count_rule_span_boundary_is_one_minute():
    line = "la même phrase encore et encore"
    assert quality.find_repetition(loop_segments(line, 10, 5.9), audio_duration_s=3237) is None
    finding = quality.find_repetition(loop_segments(line, 10, 6.0), audio_duration_s=3237)
    assert finding is not None and finding["rule"] == "count"


def test_a_frequent_short_line_cannot_hide_a_loop_that_holds_a_minute():
    """Every line is judged: A ×20 at 0.5 s is the most repeated substantial
    line, B ×10 at 8 s is the loop. 'Donc,' ×20 is the most repeated line of all."""
    a = loop_segments("une phrase fréquente mais très courte", 20, 0.5)
    b = [{**s, "start": s["start"] + 100, "end": s["end"] + 100}
         for s in loop_segments("la boucle qui occupe une minute", 10, 8.0)]
    donc = [{**s, "start": s["start"] + 300, "end": s["end"] + 300}
            for s in loop_segments("Donc,", 20, 0.2)]
    finding = quality.find_repetition(a + b + donc, audio_duration_s=10000)
    assert finding is not None and finding["rule"] == "count"
    assert finding["text"] == "la boucle qui occupe une minute"
    assert finding["repeats"] == 10 and finding["worst_line_span_s"] == 80.0


def test_loop_run_boundaries_three_lines_of_five_words():
    """Exactly RUN_LENGTH copies of an exactly MIN_WORDS line is a run."""
    assert quality.find_loop_runs(loop_segments("un deux trois quatre cinq", 3, 1.0)) == [1, 2]
    assert quality.find_loop_runs(loop_segments("un deux trois quatre", 3, 1.0)) == []
    assert quality.find_loop_runs(loop_segments("un deux trois quatre cinq", 2, 1.0)) == []


def local_loop_segments() -> list[dict]:
    """A synthetic long meeting: one local whisper loop (×5 then ×8, back to
    back, 14 s) inside 2,327 segments of speech in a 10,600 s meeting. The
    count rule without a span condition sends the whole meeting to failed/."""
    speech = [{"start": i * 4.0, "end": i * 4.0 + 3.0, "text": f"phrase réelle numéro {i}",
               "words": []} for i in range(2314)]
    loop = [{"start": 6600.0 + i, "end": 6601.0 + i,
             "text": "Voici la phrase longue de la boucle." if i < 5
             else "Voici la phrase de la boucle.", "words": []} for i in range(13)]
    return speech[:1300] + loop + speech[1300:]


def test_a_short_local_loop_does_not_fail_a_long_meeting():
    segments = local_loop_segments()
    assert len(segments) == 2327
    assert quality.find_repetition(segments, audio_duration_s=10600.0) is None


def test_a_short_local_loop_is_marked_keeping_the_first_copy():
    segments = local_loop_segments()
    flagged = quality.find_loop_runs(segments)
    assert len(flagged) == 4 + 7
    assert 1300 not in flagged and 1305 not in flagged, "the first copy of each run stays"
    assert {segments[i]["text"] for i in flagged} == {
        "Voici la phrase longue de la boucle.", "Voici la phrase de la boucle."}


def test_loop_runs_leave_real_repetition_alone():
    """Short lines repeat in real speech ('Non. Non. Non.'); a substantial line
    said twice in a row is ordinary."""
    assert quality.find_loop_runs(loop_segments("Non.", 4, 0.5)) == []
    assert quality.find_loop_runs(loop_segments("Je le dis deux fois maintenant.", 2, 2.0)) == []
    scattered = []
    for i in range(6):
        scattered += [{"start": i * 2.0, "end": i * 2.0 + 1, "text": "une phrase qui revient souvent",
                       "words": []},
                      {"start": i * 2.0 + 1, "end": i * 2.0 + 2, "text": f"autre {i}", "words": []}]
    assert quality.find_loop_runs(scattered) == []


def test_repetition_survives_missing_duration():
    assert quality.find_repetition(loop_segments("une ligne assez longue ici", 3, 1.0),
                                   audio_duration_s=0) is None


# --- engine configuration -----------------------------------------------------

MINIMAL_CONFIG = '[paths]\njobs_root="~/j"\narchive="~/a"\nvault="~/v"\n'


def test_a_non_whisper_engine_in_config_is_rejected_at_load(tmp_path: Path):
    """whisper.cpp is the only engine. A config that asks for another one must
    fail loudly, not run whisper while the user believes otherwise."""
    path = tmp_path / "config.toml"
    path.write_text(MINIMAL_CONFIG + '[transcribe]\nengine="apple"\n')
    with pytest.raises(ConfigError, match="apple"):
        load(path)


def test_an_engine_key_is_refused_even_when_it_says_whisper(tmp_path: Path):
    """Nothing reads the key, so a config that sets it is wrong about something."""
    path = tmp_path / "config.toml"
    path.write_text(MINIMAL_CONFIG + '[transcribe]\nengine="whisper"\n')
    with pytest.raises(ConfigError, match="does not read"):
        load(path)


@pytest.mark.parametrize("body", [
    MINIMAL_CONFIG + '[tools]\ntranscribe="scribe-transcribe"\n',
    MINIMAL_CONFIG.replace('vault="~/v"\n', 'vault="~/v"\nglossary="~/g.txt"\n'),
])
def test_retired_apple_engine_keys_are_rejected_at_load(tmp_path: Path, body: str):
    """A key that nothing reads is a bug: the user edits it and nothing changes."""
    path = tmp_path / "config.toml"
    path.write_text(body)
    with pytest.raises(ConfigError, match="does not read"):
        load(path)


def test_engine_name_reports_the_whisper_model(cfg: Config):
    whisper = Config(**{**cfg.__dict__, "whisper_model": Path("/m/ggml-large-v3-turbo.bin")})
    assert whisper.engine_name == "whisper.cpp/ggml-large-v3-turbo"


def test_config_without_an_engine_key_loads(tmp_path: Path):
    path = tmp_path / "config.toml"
    path.write_text(MINIMAL_CONFIG + '[transcribe]\ndefault_language="fr"\n')
    assert load(path).engine_name.startswith("whisper.cpp/")


def test_missing_whisper_model_names_the_path(cfg: Config, tmp_path: Path):
    whisper = Config(**{**cfg.__dict__, "whisper_model": tmp_path / "absent.bin"})
    with pytest.raises(ToolError, match="absent.bin"):
        engines.transcribe_track(whisper, tmp_path / "a.wav", language="fr", locale="fr-FR",
                                 out=tmp_path / "o.json", work_prefix=tmp_path / "w",
                                 duration_s=60)


def test_missing_vad_model_fails_instead_of_running_without_vad(cfg: Config, tmp_path: Path,
                                                                monkeypatch):
    """VAD is mandatory (D-11). A missing VAD model must stop the job before
    whisper runs, never fall back to a run without --vad."""
    model = tmp_path / "m.bin"
    model.write_bytes(b"x")
    whisper = Config(**{**cfg.__dict__, "whisper_model": model,
                        "whisper_vad_model": tmp_path / "absent-vad.bin"})
    monkeypatch.setattr(engines, "run", lambda *a, **k: pytest.fail("no tool may run"))
    with pytest.raises(ToolError, match="absent-vad.bin"):
        engines.transcribe_track(whisper, tmp_path / "a.wav", language="fr", locale="fr-FR",
                                 out=tmp_path / "o.json", work_prefix=tmp_path / "w",
                                 duration_s=60)


def write_transcript(job, role: str, segments: list[dict], engine="whisper.cpp/x") -> None:
    job.work.mkdir(parents=True, exist_ok=True)
    (job.work / f"transcript-{role}.json").write_text(json.dumps(
        {"engine": engine, "locale": "fr-FR", "audio_duration_s": 3237.0,
         "elapsed_s": 1.0, "segments": segments}))


def test_check_stage_fails_a_looped_transcript(cfg: Config):
    """End of the chain: a looping engine lands the job in failed/, not the vault."""
    job = make_job(cfg)
    for role in ("mic", "sys"):
        write_transcript(job, role, loop_segments("une phrase répétée sans fin ici", 45, 27.4))
    with pytest.raises(stages.StageError, match="looped"):
        stages.check(cfg, job)


def test_check_runs_for_jobs_whose_transcribe_already_completed():
    """The reason check is its own stage: a job interrupted after transcribe (or
    written by the pre-D-21 code) resumes PAST transcribe. A tail on transcribe
    would never see it."""
    names = [name for name, _ in stages.PIPELINE]
    assert names.index("check") == names.index("transcribe") + 1
    assert names.index("check") < names.index("render")


def test_diarize_sits_between_check_and_merge():
    """diarize reads `transcript-<role>.json` and writes the `diarization.json`
    merge applies (D-21) — a data dependency on both sides, held only by this
    list. Before transcribe it finds no transcript; after merge, merged.json is
    written with no turns in existence and the note publishes unlabelled."""
    names = [name for name, _ in stages.PIPELINE]
    assert names.index("transcribe") < names.index("diarize") < names.index("merge")
    # Not a data dependency, a cost one: no point embedding a transcript that
    # the repetition tripwire is about to send to failed/.
    assert names.index("check") < names.index("diarize")


def test_check_publishes_a_job_with_a_short_loop_and_render_omits_the_repeats(cfg: Config):
    """End to end for the local loop: check passes and records the omission, merge tags
    the repeats without deleting them, and the note prints each line once."""
    from scribe_pipeline.render import render_note

    job = make_job(cfg)
    write_transcript(job, "mic", local_loop_segments())
    write_transcript(job, "sys", [])
    result = stages.check(cfg, job)
    assert result["segments_checked"] == {"mic": 2327, "sys": 0}
    assert result["loop_lines"] == {"mic": 11}

    stages.merge(cfg, job)
    merged = json.loads((job.work / "merged.json").read_text(encoding="utf-8"))["segments"]
    assert len(merged) == 2327, "nothing is deleted from transcript.json"
    assert sum(1 for s in merged if s.get("loop")) == 11

    _, note = render_note(cfg, job, job.meta(), merged, None)
    assert note.count("Voici la phrase de la boucle.") == 1
    assert note.count("Voici la phrase longue de la boucle.") == 1
    assert "phrase réelle numéro 2313" in note


def test_check_passes_a_clean_transcript(cfg: Config):
    job = make_job(cfg)
    for role in ("mic", "sys"):
        write_transcript(job, role, [{"start": i, "end": i + 1, "text": f"ligne {i}", "words": []}
                                     for i in range(50)])
    assert stages.check(cfg, job)["segments_checked"] == {"mic": 50, "sys": 50}


def test_transcribe_reports_the_engine_that_made_the_bytes(cfg: Config):
    """Provenance (D-17) must come from the cached transcripts, not from what
    the config says now — a job can be resumed after a model switch."""
    job = make_job(cfg)
    for role in ("mic", "sys"):
        write_transcript(job, role, [{"start": 0, "end": 1, "text": "a", "words": []}],
                         engine="whisper.cpp/ggml-large-v3")
    configured = Config(**{**cfg.__dict__, "whisper_model": Path("/m/ggml-large-v3-turbo.bin")})
    result = stages.transcribe(configured, job)
    assert result["engine"] == "whisper.cpp/ggml-large-v3"   # not the configured turbo


def test_whisper_command_pins_the_two_non_negotiables(cfg: Config, tmp_path: Path, monkeypatch):
    """-mc 0 and VAD are the difference between a transcript and 20 minutes of
    fiction (D-21). Neither may be dropped by a later refactor without a test
    going red."""
    model = tmp_path / "ggml-large-v3-turbo.bin"
    vad = tmp_path / "ggml-silero.bin"
    model.write_bytes(b"x")
    vad.write_bytes(b"x")
    whisper = Config(**{**cfg.__dict__, "whisper_model": model, "whisper_vad_model": vad})

    calls = []

    def fake_run(cmd, timeout_s=None, **kwargs):
        calls.append(cmd)
        if cmd[0] == "whisper-cli":
            prefix = Path(cmd[cmd.index("-of") + 1])
            prefix.with_suffix(".json").write_text(json.dumps(
                {"transcription": [whisper_segment(" bonjour", 0, [(" bonjour", 0, 400, 0.9)])]}))
        else:  # ffmpeg writes the .part file the adapter renames
            Path(cmd[-1]).write_bytes(b"RIFF")
        return None

    monkeypatch.setattr(engines, "run", fake_run)
    out = tmp_path / "transcript-single.json"
    engines.transcribe_track(whisper, tmp_path / "audio.wav", language="fr", locale="fr-FR",
                             out=out, work_prefix=tmp_path / "whisper-single", duration_s=60)

    # The downsample writes .part, so ffmpeg cannot infer the muxer from the
    # extension — a stubbed run() hides this, a real one exits 234.
    ffmpeg_cmd = next(c for c in calls if c[0] == "ffmpeg")
    assert ffmpeg_cmd[-1].endswith(".part")
    assert ffmpeg_cmd[ffmpeg_cmd.index("-f") + 1] == "wav"

    whisper_cmd = next(c for c in calls if c[0] == "whisper-cli")
    assert whisper_cmd[whisper_cmd.index("-mc") + 1] == "0"
    assert "--vad" in whisper_cmd and str(vad) in whisper_cmd
    assert whisper_cmd[whisper_cmd.index("-l") + 1] == "fr"   # pinned, never auto (D-10)
    # No prompt reaches whisper: -mc 0 makes a prompt inert, and a
    # silently-inert option is worse than an absent one.
    assert "--prompt" not in whisper_cmd
    assert json.loads(out.read_text(encoding="utf-8"))["engine"] == "whisper.cpp/ggml-large-v3-turbo"


def test_missing_transcription_key_fails_loudly(tmp_path: Path):
    """A renamed key in a future whisper.cpp must not become an empty note that
    archives cleanly — that is the silent omission D-21 rejected the Apple engine for."""
    with pytest.raises(ToolError, match="transcription"):
        engines._from_whisper_json({"segments": []}, engine="e", locale="fr-FR",
                                   audio_duration_s=10, elapsed_s=1)


def test_whisper_downsample_survives_interruption(cfg: Config, tmp_path: Path, monkeypatch):
    """A truncated 16 kHz copy left by an interrupted job must not be trusted on
    resume — it would transcribe half a meeting and report success."""
    model = tmp_path / "m.bin"; model.write_bytes(b"x")
    vad = tmp_path / "v.bin"; vad.write_bytes(b"x")
    whisper = Config(**{**cfg.__dict__, "whisper_model": model, "whisper_vad_model": vad})
    work_prefix = tmp_path / "whisper-single"

    def die(cmd, timeout_s=None, **kwargs):
        Path(cmd[-1]).write_bytes(b"RIFF truncated")
        raise ToolError("interrupted")

    monkeypatch.setattr(engines, "run", die)
    with pytest.raises(ToolError):
        engines.transcribe_track(whisper, tmp_path / "a.wav", language="fr", locale="fr-FR",
                                 out=tmp_path / "o.json", work_prefix=work_prefix, duration_s=60)
    assert not work_prefix.with_name("whisper-single-16k.wav").exists()
    assert work_prefix.with_name("whisper-single-16k.wav.part").exists()  # forensics, not trusted
