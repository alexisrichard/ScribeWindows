# Inherited decisions

The pipeline is a copy of the pipeline of the macOS version (W-06). Its code cites the decisions
of that project as `D-xx`. This file gives the technical content of each one. The original
records are not in this repository.

| Decision | Content |
|---|---|
| D-05 | No summary and no LLM stage. The verbatim transcript is the deliverable. |
| D-10 | The language is pinned per job. The engine never detects it on its own. |
| D-11 | VAD (Silero) is mandatory before whisper: whisper invents text in silence. |
| D-13 | Calls use two tracks (mic = Me, sys = Them) instead of diarization. The roles are ground truth. |
| D-14 | Audio is archived as Opus at 24–32 kbps, outside the vault. Audio expires after 90 days; text stays. |
| D-15 | `transcript.json`, with word timestamps and confidence, goes next to the note. |
| D-17 | `transcript.json` records the engine of each job, and transcription sits behind one function. (The engine choice of D-17 is replaced by D-21.) |
| D-19 | Raw transcripts go into `_scribe/transcripts/<year>/`, out of sight. Notes that a later step writes, outside this project, are the visible layer. |
| D-20 | Time provenance (`time_source`); measured language detection with a confidence floor (macOS only, see W-08); single-track diarization with sherpa-onnx that never blocks a job (neutral labels S1, S2; titanet model set in config). |
| D-21 (engine) | whisper.cpp `large-v3-turbo` with VAD. `--max-context 0` is pinned (with the default, a measured run looped over 38 % of a meeting). Token offsets move onto the segment clock. Known subtitle lines are dropped. A repetition tripwire sends a looped transcript to `failed/`. Chosen because the failure of whisper (invented text) can be detected, and an omission cannot. |
| D-21 (diarization) | One embedding per transcript sentence, then cosine k-means (fit on sentences of 0.6 s or more, fixed seed), instead of speaker turns. |
| D-22 | The capture app starts at login in a way that the user can see and turn off. Registration happens once and is never forced again. |
| D-23 | Recording starts only when a human picks a mode. No automatic start. The mode is declared, never inferred. |
| D-24 | The capture side measures overload as well as silence. A peak above full scale goes into the job notes. |
| D-25 | Crosstalk suppression needs two signals: a text match and an audio veto (mic energy while sys is silent). Suppressed lines are tagged, never deleted. |
| D-26 | A short local loop is marked on the note, not failed. |
| D-27 | A calendar event must cover at least 25 % of the shorter span (event or recording). Otherwise every event in the window is attached as a candidate. |
| D-28 | A word-count lead can settle a narrow language probe. When detection gives no answer, the note carries `language_uncertain: true`. |
