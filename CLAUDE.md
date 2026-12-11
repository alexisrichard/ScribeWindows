# CLAUDE.md — ScribeWindows

Windows version of scribe: meeting capture, local transcription, markdown notes.
The repository is meant to be open source: no personal data, no names, no real meeting speech.

**If the user asks you to install or configure Scribe, follow `docs/AGENT-SETUP.md` and ignore the
rest of this file.** The rest is for development.

## Session start

1. Read `docs/ARCHITECTURE.md` and `docs/DECISIONS.md` (W-xx), then `docs/INHERITED-DECISIONS.md`
   for the `D-xx` numbers that the pipeline code cites.
2. Read `docs/CAPTURE.md` before you touch `src/`.

## Hard invariants

These lose data or consent when they break.

1. **Never delete source audio until the archive copy is verified** by checksum, on the destination.
2. **Every job folder carries `schema_version`.** The C# contract test validates `meta.json`
   against the pipeline schema. Do not weaken that test.
3. **No transcription during a recording.** The worker reads `recording.json`; the app refreshes it.
4. **The transcription language is pinned per job**, never auto-detected inside whisper.
5. **VAD before transcription, always.** Whisper invents text in silence.
6. **The vault holds text only.** Audio in the vault breaks sync.
7. **The recording state is unambiguous:** the REC box and the red icon (W-03). Recording
   starts only from an explicit menu choice.
8. **A one-track job carries role `single`, never `mic`.**

## Conventions

- **One config file**, `%USERPROFILE%\.config\scribe\config.toml`, generated from
  `installer/config.template.toml`. No hardcoded paths. A key that nothing reads is a bug.
- **Job state is directory state:** `inbox/ → processing/ → done/ | failed/`. No database.
- **Windows renames fail while a file is open.** Use the retrying helpers (`FileOps.MoveDirectory`
  in C#, the rename helper in `pipeline/src/scribe_pipeline/util.py`), never a bare rename.
- **Never trust a return code; measure the samples.** A capture can run and record silence.
- The pipeline is a copy of the macOS pipeline (W-06). When you fix a pipeline bug here, say so:
  the macOS copy probably has it too.
- `install.ps1` must run on Windows PowerShell 5.1: no `??`, no ternary, no three-argument
  `Join-Path`. Each download has a pinned SHA-256 from the publisher's metadata.

## Verification standard

"It compiles" proves nothing for the capture. Real proof is a self-test report and a real call
(see `docs/TESTING-ON-WINDOWS.md`). Keep each unverified claim in the VERIFY list of
`docs/CAPTURE.md` until a real PC confirms it, and record negative results too.

## Writing

Write English in ASD-STE100 Simplified Technical English: short sentences, active voice,
present tense, no idioms.
