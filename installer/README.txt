Scribe for Windows
==================

Scribe records Teams and in-person meetings, transcribes them on this PC with whisper.cpp,
and writes markdown notes into an Obsidian vault. Scribe processes speech locally.
Sync services and assistants with vault access can read your notes.
Keep the jobs, archive and state folders local and separate from the vault.

Install (no administrator right is necessary):

  1. Extract this zip into a folder.
  2. In that folder, open PowerShell and run:
         powershell -ExecutionPolicy Bypass -File .\install.ps1
     The installer downloads about 1.7 GB (the whisper model is most of it).
  3. Give the folder of your Obsidian vault when the installer asks.

Use:

  - Click the grey ring in the notification area (it can be in the ^ overflow).
  - Choose "Teams meeting", "In person meeting", or an app under "Other".
  - A red "REC" box shows in the bottom-right corner while Scribe records.
  - Choose "Stop and save" at the end. The note appears in the vault some minutes later.
  - Ctrl+Alt+Shift+D stops and DELETES the recording at once.

Tell the participants that you record. Ask for their consent first.

The folder vault-kit holds starter files for organized notes, written by an AI assistant.
See phase 4 of https://github.com/alexisrichard/ScribeWindows/blob/main/docs/AGENT-SETUP.md

Test before the first real meeting:

  %LOCALAPPDATA%\Scribe\app\ScribeCapture.exe --self-test in-person 10
  %LOCALAPPDATA%\Scribe\app\ScribeCapture.exe --self-test teams 20   (during a Teams test call)

Each test shows a report. Share the result and which track was silent if a test fails.
For a transcription problem, review this limited diagnostic in PowerShell before sharing it.

  & "$env:LOCALAPPDATA\Scribe\venv\Scripts\scribe.exe" status --report

Job IDs include recording times. Use status --storage to inspect local paths and failed job
size privately. Keep recordings, job folders, raw logs and transcripts private.

Updates and removal

  Finish recording. Wait for transcription to finish. Quit Scribe before setup.
  Use a separate program folder outside the vault and the data folders.
  Run the installer again to update. It keeps the configuration.
  Once private Python is ready, setup checks for folder and model changes
  before downloading the audio tools and models. Review the paths it lists.
  Add -MigrateConfig to the same command to update those generated paths.
  Setup keeps a backup of config.toml and keeps your custom settings.

Uninstall:

  powershell -ExecutionPolicy Bypass -File .\install.ps1 -Uninstall
  Setup removes only registered program files with matching checksums.
  It keeps recordings, the vault, and files that you changed or added.
  Earlier releases have no manifest. Setup refuses to remove an unregistered folder.
  After an upgrade, files from an earlier release can remain in the program folder.
