Scribe for Windows
==================

Scribe records Teams and in-person meetings, transcribes them on this PC with whisper.cpp,
and writes markdown notes into an Obsidian vault. No audio and no text leave this PC.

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

Each test shows a report. Send the report.txt file if something fails.

Uninstall:

  powershell -ExecutionPolicy Bypass -File .\install.ps1 -Uninstall
  Your recordings (%USERPROFILE%\Scribe) and your vault stay.
