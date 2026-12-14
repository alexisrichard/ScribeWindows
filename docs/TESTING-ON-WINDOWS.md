# First test on a Windows PC

This procedure is for the first person who installs Scribe on a real PC. It takes about
30 minutes, most of it for the download. Send the files of step 5 back.

## Before you start

- Windows 11, or Windows 10 build 20348 or later (`winver` shows the build).
- An x64 PC. 8 GB of RAM or more. 3 GB of free disk.
- New Teams (the app named "Microsoft Teams", process `ms-teams.exe`).
- Headphones are better: on speakers, the far end reaches the microphone too.

## 1. Install

1. Download `ScribeWindows-<version>.zip` from the
   [latest release](https://github.com/alexisrichard/ScribeWindows/releases/latest), under
   "Assets", and extract it.
2. Open PowerShell in the extracted folder and run:

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\install.ps1
   ```

3. Give a folder for the notes when the installer asks (any empty folder is good for a test).

Expected: the last line is "Scribe is installed". A grey ring is in the notification area,
maybe under the `^` arrow.

## 2. Self-test, microphone only

Speak during the test:

```powershell
& "$env:LOCALAPPDATA\Scribe\app\ScribeCapture.exe" --self-test in-person 10
```

Expected: `single: ... -> carries audio` and `RESULT PASS`. Speak in a normal voice: a track
below -60 dBFS fails.

If the track is SILENT: Settings > Privacy & security > Microphone > "Let desktop apps access
your microphone" must be on.

## 3. Self-test, Teams

1. In Teams, start a test call (Settings > Devices > "Make a test call"), or play a video in a
   Teams meeting.
2. While Teams plays audio, run:

   ```powershell
   & "$env:LOCALAPPDATA\Scribe\app\ScribeCapture.exe" --self-test teams 20
   ```

Expected: `mic ... carries audio`, `sys ... carries audio`, `RESULT PASS`, and
`packets with an estimated timestamp: 0`.

## 4. A real recording

1. Click the grey ring and choose **In person meeting**. A red "REC" box appears in the
   bottom-right corner.
2. Talk for two minutes (two people if possible), then choose **Stop and save**.
3. Wait some minutes. A note appears in the vault folder under `_scribe\transcripts`.
4. Do the same with **Teams meeting** during a short call with a colleague.
   Tell the colleague that you record.

## 5. What to send back

- Your Windows version, the steps you tried, the expected result and what happened.
- The result of each self-test, including which track was silent.
- If transcription failed, review this summary locally before sharing it.

  ```powershell
  & "$env:LOCALAPPDATA\Scribe\venv\Scripts\scribe.exe" status --report
  ```

Job IDs include recording times. Omit them if needed. Keep audio, transcripts, notes,
full logs, configuration files and job folders private. Older releases may lack the report
command. In that case, send only the stage that failed and any diagnostic code.
