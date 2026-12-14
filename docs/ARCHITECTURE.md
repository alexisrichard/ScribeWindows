# Architecture

## The central idea

One pipeline, one contract. The capture app is a small front end. Its only job is to produce a
**job folder**. All the expensive work happens once, downstream, behind that contract.

```
  ScribeCapture.exe (C#) ──▶  inbox/<job-id>/  ──▶  scribe worker (Python)  ──▶  vault + archive
  scribe process (manual) ─┘     (contract)
```

The pipeline is a copy of the pipeline of the macOS version of this project, which is not published. Both
versions write the same job contract. A job folder from one machine is valid on the other.

## Job contract

A job is a directory. Its name is `<ISO 8601 UTC start>-<six random characters>`, for example
`2026-08-14T093012Z-a1b2c3`.

```
inbox/2026-08-14T093012Z-a1b2c3/
  mic.wav        48 kHz 16-bit mono, your microphone             (role "mic", label "Me")
  sys.wav        48 kHz 16-bit mono, the meeting app's audio     (role "sys", label "Them")
  audio.wav      instead of the two above, for a microphone-only job (role "single")
  meta.json      written LAST: its presence is the completion signal
```

Rules:

- **The worker sees a job folder only when it is complete.** The app assembles it in
  `.tmp/<job-id>/`, writes `meta.json` last, then renames the folder into `inbox/`.
- **`schema_version` is mandatory.** The schema is
  `pipeline/src/scribe_pipeline/schemas/job-meta.schema.json`. A C# test validates the
  app's `meta.json` against it, so the two sides cannot drift apart without a red build.
- **A one-track job has role `single`, never `mic`.** The pipeline diarizes only when the roles
  are exactly `["single"]`. A lone `mic` track is never diarized and every voice becomes "Me".
- The app writes `"source": "windows"` and `process_name` (for example `ms-teams.exe`).

## Pipeline states

Directory state, not database state. Each move is a rename on the same volume.

```
inbox/        the worker has not started
processing/   the worker owns it; progress.json makes it resumable
done/         finished; pruned after done_keep_days
failed/       needs a human; the app shows a notification
```

Windows refuses a rename while another process holds a file in the folder open (Defender, the
search indexer). Both sides retry for about five seconds before they fail.

## Pipeline stages

Validate → prepare (16 kHz for whisper; originals kept) → VAD (Silero, mandatory) → transcribe
(whisper.cpp `large-v3-turbo`, language pinned per job) → merge (Me / Them by track) → diarize
(one-track jobs only) → crosstalk suppression (two-track jobs) → render → publish into the vault
→ archive (Opus, checked by SHA-256 before the source is released) → cleanup.

## Components

| Component | Language | Runs as | Owns |
|---|---|---|---|
| `ScribeCapture.exe` | C# (.NET 10, WinForms) | per-user app, starts at login | WASAPI capture, indicator, job folder, worker start |
| `Scribe.Core` | C#, portable | library | job contract, WAV, alignment, recovery, watchdog |
| `scribe` | Python | started by the app | everything after the job contract |
| `install.ps1` | PowerShell 5.1 | by the user, once | tools, models, config, shortcut |

There is no Windows service and no scheduled task. The app starts `scribe worker` after each
job, at app start, and every 10 minutes. The worker holds a lock, so a second start exits.

## Capture (Windows)

See [CAPTURE.md](CAPTURE.md). In short:

- **Microphone:** WASAPI shared mode, default input device.
- **Meeting audio:** WASAPI *process loopback* on the process tree of the meeting app. Only that
  app is captured: other sounds of the PC stay out of the recording.
- **Alignment:** the two streams are independent. Each packet goes to its position on the
  performance counter (decision W-01).

## Filesystem layout

```
%USERPROFILE%\.config\scribe\config.toml   the only place that paths live
%USERPROFILE%\.local\state\scribe\         recording.json, logs, worker.lock, self-test reports
%USERPROFILE%\Scribe\                       inbox, processing, done, failed, .tmp, archive
%LOCALAPPDATA%\Scribe\                      app, venv, private Python, tools, models
<vault>\_scribe\transcripts\                the notes
```

The archive is outside the vault on purpose: audio in an Obsidian vault breaks sync.

## Trust boundaries

Audio and text stay on the PC. No component sends data to a network service. The installer
downloads tools and models once, from pinned URLs, and checks each SHA-256.

## Pipeline retries and live capture

`scribe resume` holds the worker lock while it moves a failed or interrupted job
back to the inbox. It can pin a new language for every track. The worker checks
stage results against the language, locale and echo setting before it skips work.
A compatible track remains available after an interruption. Publication compares
the exact job ID in the note header and preserves notes with a different language.

The echo filter reads four seconds of PCM at a time. Speaker processing reads one
second at a time and keeps the samples needed for overlapping sentences. An index
maps exact times to speaker labels. Older intervals use the overlap rule.

A new recording interrupts decoding, speaker processing and Opus encoding. The
worker returns the job to the inbox and retries the incomplete step later.

## Inbox and archive checks

The worker reads one sorted batch at a time. It checks capture, metadata and discard requests before each claim.
After each batch it scans again for new jobs.

Before it removes a completed job, the worker verifies the archived mix, transcript and metadata against their SHA-256 values.
It keeps the originals after an archive failure. It retries on the next pass.
The tray app and `scribe status` show the warning. Only `retention --apply` records intentional expiry of the matching mix.

## Update recovery

Setup compares the extracted executable, wheel, dependency list and template with `payload.json`.
Use the [release verification procedure](RELEASE.md) to check the source of the ZIP.
Setup prepares the app, tools, models and virtual environment under `.scribe-update`.
It keeps the private Python path stable. It restores the previous folders, manifest and config if startup checks fail.
After an interruption, run setup again with the same configuration path to complete recovery.
