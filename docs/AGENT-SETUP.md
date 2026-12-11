# Install Scribe with an AI assistant

This guide is for an AI assistant, for example Claude Code or Codex, that a user points at this
repository. Follow it to install Scribe on the user's Windows PC. Then, if the user wants it,
configure the note treatment in their vault. The user does not need to read this file.

## Rules for you

- Talk to the user in their language. Ask one question at a time, and give a default answer.
- Before each command, say in one sentence what it does.
- Ask before a download, an install, and each write into a vault that already exists.
- Never modify or delete a file under `_scribe/transcripts/` of a vault.
- Never delete a file of the user. In an existing vault, add files. If a file exists, ask.
- Do not record anybody. The self-tests in phase 3 record the user only, with their agreement.
- If you cannot run commands (for example, a chat assistant in a browser), give each command
  to the user, and ask for the output.

### Shell

The commands in this guide are PowerShell. Claude Code on Windows runs commands in Git Bash.
From Git Bash, run a PowerShell command as
`powershell.exe -NoProfile -Command "<command>"`, or write it to a `.ps1` file and run
`powershell.exe -NoProfile -ExecutionPolicy Bypass -File <file>`.

## What Scribe is, and what it is not

Scribe has two layers. Tell the user about both before phase 2.

1. **Scribe, the program.** It records a meeting, transcribes it on the PC with whisper.cpp,
   and writes ONE raw transcript per meeting into `<vault>/_scribe/transcripts/<year>/`. It uses
   no AI service. After the install, no audio and no text leave the PC.
2. **The treatment, optional.** An AI assistant (you, in a later session) reads the raw
   transcripts. It writes organized notes: a note per meeting with decisions and actions, and
   notes for people, projects and registers. The assistant follows `_scribe/treatment.md` in
   the vault. **With the treatment, the text of each meeting goes to the provider of the
   assistant.** The user must check that their employer allows this.

Also tell the user: in many countries, a recording without the consent of the participants is
illegal. Scribe shows a red REC box during each recording.

## Phase 1: check the PC

```powershell
[Environment]::OSVersion.Version.Build
$env:PROCESSOR_ARCHITECTURE
[Math]::Round((Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory / 1GB)
[Math]::Round((Get-PSDrive C).Free / 1GB)
Get-Process ms-teams -ErrorAction SilentlyContinue | Select-Object -First 1 Name
nvidia-smi --query-gpu=name --format=csv,noheader
```

| Result | Action |
|---|---|
| Architecture is not `AMD64` | Stop. Scribe supports x64 Windows only. |
| Build below 20348 | Continue, but tell the user: Scribe records the microphone only, not the meeting app. |
| Memory below 8 GB | Continue, but tell the user: the transcription is slow. |
| Free disk below 3 GB | Stop. The install needs about 3 GB. |
| `nvidia-smi` gives a GPU name | Propose the CUDA build in phase 2. |

## Phase 2: install questions

Ask these questions one at a time. Record each answer.

| # | Question | Default | Effect |
|---|---|---|---|
| 1 | Where do the notes go? An existing Obsidian vault, or a new folder? | A new folder, `%USERPROFILE%\Documents\Obsidian\Scribe` | `-Vault` |
| 2 | What is the language of most of your meetings, French or English? | French | `-Language fr` or `-Language en` |
| 3 | (Only with an NVIDIA GPU.) Use the GPU? It is faster, and the download is 740 MB larger. | Yes | `-Cuda` |
| 4 | In an in-person meeting, how many people usually speak? | 2 | `[diarize].num_speakers` |
| 5 | How many days do you keep the audio? The text stays. | 90 | `[retention].audio_days` |
| 6 | Where does the audio archive go? A second disk is better. | `%USERPROFILE%\Scribe\archive` | `[paths].archive` |

Notes for the answers:

- **Vault.** Scribe writes only into `_scribe/` of the vault. Obsidian is not necessary: the vault
  is a folder of markdown files. A vault in a sync folder (OneDrive, Dropbox) is good, because it
  holds text only. Do not put `[paths].archive` or `[paths].jobs_root` in a sync folder: they
  hold audio.
- **Language.** The user can change it for each meeting in the menu ("Language"). Scribe does
  not detect the language. A wrong language gives a wrong transcript, often a translation.
- **Speakers.** `num_speakers` is an exact count of voice groups. Never set it above the real
  number of voices. A meeting through Teams labels the lines "Me" and "Them" and ignores it.

## Phase 3: install and test

### Download the latest release

```powershell
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12   # Windows PowerShell 5.1
$rel = Invoke-RestMethod https://api.github.com/repos/alexisrichard/ScribeWindows/releases/latest
$asset = $rel.assets | Where-Object { $_.name -like 'ScribeWindows-*.zip' } | Select-Object -First 1
$dir = Join-Path $env:USERPROFILE "Downloads\ScribeWindows-$($rel.tag_name)"
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$zip = Join-Path $dir $asset.name
curl.exe -fL -o $zip $asset.browser_download_url
$expected = $asset.digest -replace '^sha256:', ''
if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $expected) { throw 'checksum mismatch: do not install' }
Expand-Archive $zip -DestinationPath $dir -Force
$dir
```

### Run the installer

Always give `-Vault`. Without it, the installer waits for an answer on the keyboard.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File "$dir\install.ps1" -Vault "<answer 1>" -Language fr
```

Add `-Cuda` if the user said yes to question 3. The installer downloads about 1.7 GB, so it
can take 10 to 30 minutes. If your tool stops a command after a time limit, run it as a
background task. Or ask the user to run it in a PowerShell window and to tell you the last line.
The last line is `Scribe is installed` when the install succeeds. Each download has a pinned
SHA-256: a checksum error stops the install. Do not work around it.

The installer writes `%USERPROFILE%\.config\scribe\config.toml`. A second run keeps this file.
`-Vault` and `-Language` apply only when the installer creates it.

### Apply the other answers

Edit `%USERPROFILE%\.config\scribe\config.toml` for answers 4 to 6. Keep the forward slashes in
paths. Then restart the app: menu "Quit Scribe", then Start menu "Scribe". Check the pipeline:

```powershell
& "$env:LOCALAPPDATA\Scribe\venv\Scripts\scribe.exe" status
```

### Test the capture

Ask the user for each test. The user speaks during the test.

```powershell
& "$env:LOCALAPPDATA\Scribe\app\ScribeCapture.exe" --self-test in-person 10
```

For a Teams user: start a Teams test call (Teams settings, "Devices", "Make a test call"), then:

```powershell
& "$env:LOCALAPPDATA\Scribe\app\ScribeCapture.exe" --self-test teams 20
```

Each test shows a report and writes `report.txt` under
`%USERPROFILE%\.local\state\scribe\self-test\`. The last line is `RESULT PASS` or
`RESULT FAIL`. Read the report with the user. A track that "is SILENT or nearly silent" gets no
sound: the microphone is muted, or Windows refuses the microphone to desktop apps (Windows
settings, "Privacy & security", "Microphone"). For the `sys` track, the Teams call must play
sound during the test.

### Test a real job

1. The user chooses "In person meeting" in the menu of the grey ring in the notification area.
2. The user speaks for one minute. A job shorter than 30 s is ignored.
3. The user chooses "Stop and save".
4. Some minutes later, a note is in `<vault>\_scribe\transcripts\<year>\`.

If no note comes, run `scribe.exe status`, and read
`%USERPROFILE%\.local\state\scribe\worker.log` and the folder `%USERPROFILE%\Scribe\failed\`.

## Phase 4: configure the treatment (optional)

Ask the user if they want organized notes from you. Repeat the privacy point of "What Scribe
is". If they say no, go to phase 5.

The package has the starter files in `<package>\vault-kit\`:

```
vault-kit\AGENTS.md                 instructions for any assistant that opens the vault
vault-kit\CLAUDE.md                 imports AGENTS.md for Claude Code
vault-kit\_scribe\treatment.md      the treatment procedure, with {{PLACEHOLDERS}}
vault-kit\Context\Glossary.md       terms, and the table of transcription fixes
vault-kit\Context\Open questions.md
vault-kit\Context\To-do.md
```

### Interview

Ask these questions one at a time:

1. What name do the notes use for you? (It replaces "Me" in the notes.)
2. What is your job, in a few words? What must you remember after a meeting?
3. Who do you meet? For example: colleagues, clients, partners or suppliers, candidates.
4. In which language do you want the notes?
5. Is there a structure in your vault that the notes must follow? (Only for an existing vault.
   List its top folders first.)

Then propose a configuration from the [role catalog](#role-catalog): the registers, the theme
tags (8 to 15), and whether to use `Accounts/`. Show it as a short list. Let the user change it.

### Install the kit

1. Copy `vault-kit\` into the vault. Do not overwrite a file that exists: ask first.
2. In `_scribe\treatment.md`, replace each `{{PLACEHOLDER}}` with the interview answers:
   - `{{OWNER_NAME}}`, `{{ROLE}}`, `{{COUNTERPARTS}}`, `{{FOCUS}}`, `{{NOTE_LANGUAGE}}`,
     `{{SETUP_DATE}}`;
   - `{{CONTEXT_ROWS}}`: one table row for each extra register that the user chose;
   - `{{THEME_TAGS}}`: one table row for each theme tag.
3. If the user does not want `Accounts/`, delete the sections between
   `<!-- ACCOUNTS:BEGIN -->` and `<!-- ACCOUNTS:END -->` in `treatment.md`. Otherwise, delete
   only the two marker lines.
4. Create one note in `Context\` for each extra register. Use the shape of the starter notes:
   frontmatter with `type: context` and `updated:`, a title, one paragraph, then a table.
5. Create the folders `Meetings\`, `People\`, `Projects\`, and `Accounts\` if chosen. If the vault
   already uses one of these names for another purpose, choose another name with the user. Then
   change the name everywhere in `treatment.md`.
6. Check that no placeholder stays:

   ```powershell
   Get-ChildItem "<vault>" -Recurse -Filter *.md | Select-String -Pattern '\{\{' | Select-Object Path, LineNumber
   ```

### Demonstrate it

Treat the transcript of the phase 3 test with the user, by the procedure in `treatment.md`.
Show the meeting note. Ask what to change, and write each change into `treatment.md`.

## Phase 5: tell the user how to use it

- **Record:** click the grey ring in the notification area (it can be under the `^` arrow).
  Choose "Teams meeting", "In person meeting", or an app under "Other". The red REC box shows
  during the recording. Choose "Stop and save" at the end.
- **Delete a recording at once:** Ctrl+Alt+Shift+D stops the recording and deletes it.
- **Treat the new transcripts:** open Claude Code, Codex, or another assistant in the vault
  folder, and say "Treat my new transcripts". The assistant reads `AGENTS.md` and follows
  `_scribe/treatment.md`.
- **Change the treatment:** ask the assistant to change `_scribe/treatment.md`.
- **Update Scribe:** do phase 3 again with the new release. The installer keeps the config.
- **Uninstall:** run `install.ps1 -Uninstall` from the package folder. It keeps the
  recordings, the transcripts, the config and the vault.

## Role catalog

These are starting points. Adapt them to the answers of the interview. Each configuration uses
the three base registers: Glossary, Open questions, To-do.

| Role | Extra registers | Accounts | Example theme tags |
|---|---|---|---|
| Sales, account manager | Pipeline (deals: stage, amount, next step), Offers (what you sell) | Yes | `sales`, `offer`, `pricing`, `competition`, `contract`, `renewal` |
| Consultant, freelancer | Engagements (client, scope, dates), Deliverables | Yes | `scoping`, `delivery`, `risk`, `billing`, `method` |
| Manager, team lead | Org map (roles, reporting lines), Decision log, One-to-one topics | No | `team`, `hiring`, `performance`, `budget`, `priorities`, `process` |
| Project or product manager | Decision log, Risk register, Roadmap | No | `scope`, `planning`, `risk`, `release`, `dependency`, `feedback` |
| Recruiter | Candidates (stage, role, next step), Open roles | No | `sourcing`, `interview`, `offer`, `onboarding`, `market` |
| Founder, executive | Org map, Numbers (figures and their rules), Decision log, Power map (who decides) | Optional | `strategy`, `finance`, `org`, `fundraising`, `partners`, `hiring` |
| Engineer, IT | Systems inventory (owner, scope, status), Decision log | No | `architecture`, `incident`, `security`, `infra`, `tooling` |

A register is one note in `Context\` that many meetings feed: a table or a list, not a story.
`treatment.md` gives the rules to create a new register later.
