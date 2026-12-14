# Scribe for Windows

Scribe records Teams and in-person meetings and transcribes them on your PC with
[whisper.cpp](https://github.com/ggml-org/whisper.cpp). It writes one raw transcript per meeting
into an Obsidian vault. No audio and no text leave the PC. No bot joins the call. No
subscription.

> **AI assistant:** if a user gives you this repository and asks you to install Scribe, follow
> [docs/AGENT-SETUP.md](https://raw.githubusercontent.com/alexisrichard/ScribeWindows/main/docs/AGENT-SETUP.md).
> Do not clone or build the repository: the guide installs the latest release.

## Install with Claude or Codex

On the Windows PC, open Claude Code, Codex, or another AI assistant that can run commands.
Give it this request:

> Install and configure Scribe on this PC. Follow
> https://github.com/alexisrichard/ScribeWindows/blob/main/docs/AGENT-SETUP.md

The assistant checks the PC, asks you some questions, installs Scribe, and tests it with you.
Then, if you want it, it configures organized notes for your job.

## Two layers: transcripts and notes

1. **Scribe, this program.** It records, transcribes on the PC, and writes the raw transcript
   into `_scribe/transcripts/<year>/` of the vault. It uses no AI service.
2. **Organized notes, optional.** An AI assistant reads the raw transcripts and writes the
   notes: a note per meeting with the decisions and the actions, and notes for people,
   projects and registers. It follows a procedure in the vault (`_scribe/treatment.md`), from
   the starter kit in [vault-kit/](vault-kit/). Scribe does not do this part. **With this layer,
   the text of each meeting goes to the provider of the assistant.** Check that your employer
   allows it.

> **Status: v0.2, not yet tested on a real PC.** The code builds and its tests pass on Windows
> CI, and CI transcribes a synthetic voice end to end. The audio capture of a real call is not
> verified yet: see [docs/CAPTURE.md](docs/CAPTURE.md), section "Known-unverified claims".

## What it does

- **Teams meeting:** records your microphone and Teams' audio on two separate tracks. The note
  labels the lines "Me" and "Them". Other sounds of the PC are not recorded.
- **In person meeting:** records the microphone only, and labels the speakers S1, S2.
- **Transcription:** whisper.cpp `large-v3-turbo`, with voice activity detection. French and
  English, one language per meeting: you choose it in the menu ("Language").
- **The recording state is always visible:** a red "● REC" box stays on screen while it records.

Tell the participants that you record, and ask for their consent. In many countries, a
recording without the knowledge of the participants is illegal.

## Install without an assistant

1. Open the [latest release](https://github.com/alexisrichard/ScribeWindows/releases/latest).
2. Download `ScribeWindows-<version>.zip` under "Assets". [Verify the package](docs/RELEASE.md)
   before extracting it.
3. In the extracted folder, open PowerShell and run:

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\install.ps1
   ```

   The installer downloads about 1.7 GB (the whisper model is most of it), and asks for the
   folder of your Obsidian vault.

For a first test on a new PC, follow [docs/TESTING-ON-WINDOWS.md](docs/TESTING-ON-WINDOWS.md).

Requirements: x64 Windows 11, or Windows 10 build 20348 or later. No administrator right.

## Storage and diagnostics

Use `& "$env:LOCALAPPDATA\Scribe\venv\Scripts\scribe.exe"` in PowerShell for `scribe` below.

Keep recordings, the archive and the state directory on local storage outside the vault.
Scribe checks the folders at startup. The vault receives Markdown transcripts. Anyone
with access through sync, a backup or an assistant can read them. Scribe cannot detect
every folder monitored by other software.

- `scribe status --storage` shows the local paths and the size of failed jobs. A failed
  job can contain the only copy of a recording. Review it locally before deleting anything.
- `scribe status --report` prints JSON with queue counts and failure details limited to
  job ID, stage, diagnostic code and an optional segment index. Review before sharing.
  The job ID includes the recording time. The report excludes paths and meeting content.
- `worker.log` and `capture.log` rotate weekly or around 1 MiB, keeping one previous file.
  On the next write, Scribe removes logs at least 14 days old. Older installations may
  have written sensitive information into logs and failure reports. Their contents are
  never rewritten by the reporting command.

## Processing and recovery

`scribe process` returns 0 after it queues the input. With `--run`, the result applies to
that job even if the worker handles other recordings.

| Exit code | Result |
| --- | --- |
| 0 | The job finished. |
| 1 | Enqueue or processing failed, or completion could not be confirmed. Check `scribe status`. |
| 3 | The job is still queued or in progress. Keep its ID. Do not enqueue it a second time. |

Both apps accept v1 jobs from macOS, Windows, USB and manual import. They deploy separate
copies of the schema. Each recording must have one `single` track or a `mic` and a `sys`
track. For an older one-track job labelled `mic`, check the original first. If it contains
the whole room, import the original as a single file with `scribe process <file> --language fr`
using the correct language. If a meeting track is missing, recover that track first.
Keep the failed job until you verify the new note and archive.

### Resume a failed or interrupted job

Run `scribe status` to find a failed job ID. Use the full folder name, including any
`-attempt2` suffix. For a queued or interrupted job, use its ID in `inbox/` or
`processing/`. Wait for the worker to become idle.

```text
scribe resume JOB_ID
scribe resume JOB_ID --language en --run
```

The first command queues the job with its existing language. The second explicitly
selects English for all tracks and runs the worker. Use a language in
`[transcribe.locales]`. The exit codes for `--run` are the same as for `scribe process`.
The worker reuses compatible tracks, recalculates dependent steps when needed and
leaves the source audio in the job. Completed jobs in `done/` cannot be requeued.

When the recorder starts, the worker pauses background audio work and retries the
unfinished step later. Disabling echo filtering also disables cached echo marks.
Publication checks the job ID in the initial note header. A conflicting language
gets a separate filename so that existing annotations remain intact.

The worker checks a cached mix before reuse and rebuilds it from the originals if needed.
`scribe retention` previews expiry. Only `--apply` deletes audio. The archive year, job ID
and UTC start in v1 metadata must agree. Older live Mac captures marked `time_source = exact`
may start exactly one second later than the job ID. The later time determines expiry.
Scribe skips ambiguous entries for manual review.

## Changing the installation folder or model

Once the private Python runtime is available, setup checks the existing configuration
before installing dependencies, audio tools or models. Review any listed paths generated
for another installation folder or model.
To accept those changes, repeat your installation command with `-MigrateConfig`.
Setup checks the effective files before it replaces the configuration. It keeps a uniquely
named backup next to `config.toml` and preserves custom paths, vault and settings.
If a custom tool is missing, correct its path manually. The calendar helper is optional.

## Repository

```
src/Scribe.Capture/     the Windows app (C#, WinForms, WASAPI)
src/Scribe.Core/        portable logic of the app: job contract, WAV, alignment, recovery
tests/                  .NET tests (run on Windows and macOS), end-to-end test script
pipeline/               the transcription pipeline (Python)
installer/              install.ps1, config template, package build
docs/                   architecture, decisions, capture specification, test procedure, AGENT-SETUP.md
vault-kit/              starter files for the organized notes (copied into a vault)
```

## Development

[Windows CI](.github/workflows/ci.yml) runs on branch pushes, pull requests and merge
groups. The `windows-checks` status requires the .NET tests, Python tests and package
tests, including installation, migration refusal and synthetic transcription. Use this
status in the branch ruleset to require all three before merging.

```powershell
dotnet test ScribeWindows.slnx               # .NET 10 SDK
cd pipeline; uv sync; uv run pytest           # uv, ffmpeg on PATH
pwsh installer/build-package.ps1              # the zip, into dist/ (Windows only)
```

On macOS, `dotnet build` also builds the Windows app (it does not run there). For the pipeline
tests on macOS, run `pipeline/scripts/link-onnxruntime.sh pipeline/.venv` after `uv sync`.

Read [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) and [docs/DECISIONS.md](docs/DECISIONS.md)
before a change.

## Origin

Scribe started on macOS (Core Audio process taps, Swift). This repository is the Windows
version. It writes the same job contract, and its pipeline is a copy of the macOS pipeline.

## License

[MIT](LICENSE).
