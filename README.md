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
2. Download `ScribeWindows-<version>.zip` (under "Assets") and extract it.
3. In the extracted folder, open PowerShell and run:

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\install.ps1
   ```

   The installer downloads about 1.7 GB (the whisper model is most of it), and asks for the
   folder of your Obsidian vault.

For a first test on a new PC, follow [docs/TESTING-ON-WINDOWS.md](docs/TESTING-ON-WINDOWS.md).

Requirements: x64 Windows 11, or Windows 10 build 20348 or later. No administrator right.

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
