# Install Scribe with an AI assistant

This guide is for an AI assistant, for example Claude Code or Codex, that a user points at this
repository. Follow it to install Scribe on the user's Windows PC. Then, if the user wants it,
configure the note treatment in their vault. The user does not need to read this file.

## Rules for you

- Talk to the user in their language. Ask one question at a time, and give a default answer.
- Before each command, say in one sentence what it does.
- Ask before a download, an install, and each write into a vault that already exists.
- Never modify or delete a file under `_scribe/transcripts/` of a vault.
- Never overwrite or delete a file of the user.
- Do not record anybody. The tests in phase 3 record the user only, with their agreement.
- If you cannot run commands (for example, a chat assistant in a browser), give each command
  to the user, and ask for the output.

### Shell

All commands in this guide are Windows PowerShell. Windows blocks scripts by default, so run
each block of several lines as a `.ps1` file with `-ExecutionPolicy Bypass`.

**Codex, or any PowerShell shell.** Run a one-line command as it is. For a block, write it to a
file with a single-quoted here-string, then run the file:

```powershell
Set-Content -Encoding UTF8 -Path "$env:USERPROFILE\Downloads\scribe-step.ps1" -Value @'
<the block>
'@
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$env:USERPROFILE\Downloads\scribe-step.ps1"
```

**Claude Code on Windows runs Git Bash.** Bash replaces `$name` before PowerShell sees it.

- A one-line command: put it in single quotes, and use only double quotes inside it.

  ```bash
  powershell.exe -NoProfile -Command 'Get-Date -Format "yyyy-MM-dd"'
  ```

- A block: write it with a quoted heredoc (the quotes around `EOF` stop the expansion), then
  run the file.

  ```bash
  cat > ~/Downloads/scribe-step.ps1 <<'EOF'
  <the block>
  EOF
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$(cygpath -w ~/Downloads/scribe-step.ps1)"
  ```

Each command runs in a new process: a variable of one command does not exist in the next.
Delete `scribe-step.ps1` at the end.

## What Scribe is, and what it is not

Scribe has two layers. Tell the user about both before phase 2.

1. **Scribe, the program.** It records a meeting, transcribes it on the PC with whisper.cpp,
   and writes ONE raw transcript per meeting into `<vault>/_scribe/transcripts/<year>/`. It uses
   no AI service. After the install, Scribe sends no audio and no text out of the PC.
2. **The treatment, optional.** An AI assistant (you, in a later session) reads the raw
   transcripts. It writes organized notes: a note per meeting with decisions and actions, and
   notes for people, projects and registers. The assistant follows `_scribe/treatment.md` in
   the vault.

Tell the user what leaves the PC, and who must agree:

- **With the treatment, the text of each meeting goes to the provider of the assistant.** It
  includes what the other participants said. The user must check that their employer allows
  it, and must tell the participants, as for the recording.
- **During this install,** the logs, the test reports and the transcript of the test job go to
  your provider when you read them.
- **A vault in a sync folder** (OneDrive, Dropbox, Google Drive) sends each transcript to that
  service. Scribe does not do this, but the sync does.
- In many countries, a recording without the consent of the participants is illegal. Scribe
  shows a red REC box during each recording.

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
| `nvidia-smi` gives a GPU name | Ask question 3 in phase 2. |

## Phase 2: install questions

Ask these questions one at a time. Record each answer.

| # | Question | Default | Effect |
|---|---|---|---|
| 1 | Where do the notes go? An existing Obsidian vault, or a new folder? | A new folder: `Documents\Obsidian\Scribe` in the user's profile | `-Vault` |
| 2 | Are most of your meetings in French or in English? (Scribe supports these two only.) | French | `-Language fr` or `-Language en` |
| 3 | (Only with an NVIDIA GPU.) Use the GPU? It is faster, and the download is 740 MB larger. | Yes | `-Cuda` |
| 4 | In an in-person meeting, how many people usually speak? | 2 | `[diarize].num_speakers` |
| 5 | How many days do you keep the audio? The text stays. | 90 | `[retention].audio_days` |
| 6 | Where does the audio archive go? A second disk is better. | `~/Scribe/archive` | `[paths].archive` |

Notes for the answers:

- **Vault.** Give the full path, for example `C:\Users\<name>\Documents\Obsidian\Scribe`. Scribe
  writes only into `_scribe/` of the vault. Obsidian is not necessary: the vault is a folder of
  markdown files. Before you accept a vault in a sync folder, repeat the sync point above. Never
  put `[paths].archive` or `[paths].jobs_root` in a sync folder: they hold audio.
- **Language.** The user can change it for each meeting in the menu ("Language"). Scribe does
  not detect the language. A wrong language gives a wrong transcript, often a translation.
- **Speakers.** `num_speakers` is an exact count of voice groups. Never set it above the real
  number of voices. A meeting through Teams labels the lines "Me" and "Them" and ignores it.

## Phase 3: install and test

### Download and install

Run this block as one script (see [Shell](#shell)). Replace the three values on the first lines.
It downloads the latest release, checks its SHA-256, and runs the installer.
For releases with signed provenance, insert [the verification step](RELEASE.md)
at the marked line before running the script. Use the reviewed commit and release tag.
Stop on a failed verification.

```powershell
$Vault = 'C:\Users\<name>\Documents\Obsidian\Scribe'   # answer 1, a full path
$Language = 'fr'                                       # answer 2: fr or en
$Cuda = $false                                         # answer 3: $true or $false

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$rel = Invoke-RestMethod https://api.github.com/repos/alexisrichard/ScribeWindows/releases/latest
if ([version]($rel.tag_name.TrimStart('v')) -lt [version]'0.2.0') { throw "release $($rel.tag_name) is older than this guide: stop" }
$asset = $rel.assets | Where-Object { $_.name -like 'ScribeWindows-*.zip' } | Select-Object -First 1
if (-not $asset.digest) { throw 'the release gives no SHA-256: stop' }
$dir = Join-Path $env:USERPROFILE "Downloads\ScribeWindows-$($rel.tag_name)"
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$zip = Join-Path $dir $asset.name
curl.exe -fL --proto '=https' --proto-redir '=https' --silent --show-error -o $zip $asset.browser_download_url
if ($LASTEXITCODE -ne 0) { throw 'download failed' }
if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne ($asset.digest -replace '^sha256:', '')) { throw 'checksum mismatch: do not install' }
# For attested releases, verify provenance here before extraction.
Expand-Archive $zip -DestinationPath $dir -Force
Write-Host "package folder: $dir"
$installArgs = @{ Vault = $Vault; Language = $Language; Unattended = $true }
if ($Cuda) { $installArgs.Cuda = $true }
& (Join-Path $dir 'install.ps1') @installArgs
```

The installer downloads about 1.7 GB, so it can take 10 to 30 minutes. If your tool stops a
command after a time limit, run the script as a background task. Or ask the user to run it in a
PowerShell window and to tell you the result.

The install succeeds when the script ends with exit code 0, and a line starts with
`Scribe is installed`. Each download has a pinned SHA-256: a checksum error stops the install.
Do not work around it. Remember the package folder: phase 4 uses it.

The installer writes `config.toml` in `.config\scribe\` of the user's profile. A second run keeps
this file. The installer uses `-Vault` and `-Language` only when it creates the file.
Once private Python is ready, setup checks for changes before downloading audio tools
and models. If setup lists paths from a previous folder or a different model, review them.
After the user confirms the move or model change, repeat setup with `-MigrateConfig`.
The installer checks required tools and models before it updates the generated values.
It saves a copy of the previous config next to the file. Custom paths stay unchanged.

### Apply the other answers

Edit `$env:USERPROFILE\.config\scribe\config.toml` for answers 4 to 6. Use forward slashes in
paths, or `~` for the user's profile. Then restart the app: menu "Quit Scribe", then Start menu
"Scribe". Check the pipeline:

```powershell
& "$env:LOCALAPPDATA\Scribe\venv\Scripts\scribe.exe" status
```

### Test the capture

Ask the user before each test. The user speaks during the test. At the end, a window shows the
report: tell the user to read it and to click OK. The command waits until then.

```powershell
(Start-Process "$env:LOCALAPPDATA\Scribe\app\ScribeCapture.exe" -ArgumentList '--self-test','in-person','10' -Wait -PassThru).ExitCode
```

For a Teams user, start a Teams test call first (Teams settings, "Devices", "Make a test call").
Then run the same command with `'teams','20'` in place of `'in-person','10'`.

Exit code 0 is a pass. Read the newest report:

```powershell
Get-ChildItem "$env:USERPROFILE\.local\state\scribe\self-test" -Directory | Sort-Object Name | Select-Object -Last 1 | ForEach-Object { Get-Content (Join-Path $_.FullName 'report.txt') }
```

The last line is `RESULT PASS` or `RESULT FAIL`. A track that "is SILENT or nearly silent" gets
no sound: the microphone is muted, or Windows refuses the microphone to desktop apps (Windows
settings, "Privacy & security", "Microphone"). For the `sys` track, the Teams call must play
sound during the test.

### Test a real job

1. The user chooses "In person meeting" in the menu of the grey ring in the notification area.
2. The user speaks for one minute. Scribe ignores a job shorter than 30 s.
3. The user chooses "Stop and save".
4. Some minutes later, a note is in `<vault>\_scribe\transcripts\<year>\`.

If no note appears, run `& "$env:LOCALAPPDATA\Scribe\venv\Scripts\scribe.exe" status --report`.
Review only the stage and diagnostic code needed for troubleshooting. Job IDs include
recording times. On earlier releases, ask the user to check the stage locally.
The user can review folders and failed job size locally with `status --storage`.
Keep audio, notes, raw logs and the contents of failed jobs private.

## Phase 4: configure the treatment (optional)

Ask the user if they want organized notes from you. Repeat what leaves the PC (see
[What Scribe is](#what-scribe-is-and-what-it-is-not)). If they say no, go to phase 5.

The package folder of phase 3 has the starter files in `vault-kit\`:

```
AGENTS.md                   instructions for any assistant that opens the vault
CLAUDE.md                   imports AGENTS.md for Claude Code
_scribe\treatment.md        the treatment procedure, with {{PLACEHOLDERS}}
Context\Glossary.md         terms, and the table of transcription fixes
Context\Open questions.md
Context\To-do.md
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

1. Copy the files. This block copies the CONTENT of `vault-kit\` into the vault, and never
   overwrites a file. It lists each file that it skips.

   ```powershell
   $kit = (Resolve-Path '<package folder>\vault-kit').Path.TrimEnd('\')
   $Vault = '<vault>'
   Get-ChildItem $kit -Recurse -File | ForEach-Object {
       $target = Join-Path $Vault $_.FullName.Substring($kit.Length).TrimStart('\')
       if (Test-Path -LiteralPath $target) { Write-Host "SKIPPED (exists): $target" }
       else {
           New-Item -ItemType Directory -Force -Path (Split-Path $target) | Out-Null
           Copy-Item -LiteralPath $_.FullName -Destination $target
           Write-Host "copied: $target"
       }
   }
   ```

2. For each skipped file, ask the user. If the vault already has an `AGENTS.md` or a
   `CLAUDE.md`, add the content of the kit file to it as a new section, with the user's
   agreement. The assistant of the vault must find the link to `_scribe/treatment.md`.
3. Replace each placeholder in the files that you copied, and only in them:
   - In all copied files: `{{SETUP_DATE}}` (today, `YYYY-MM-DD`).
   - In `_scribe\treatment.md`: `{{OWNER_NAME}}`, `{{ROLE}}`, `{{COUNTERPARTS}}`, `{{FOCUS}}`,
     `{{NOTE_LANGUAGE}}`, `{{ACCOUNTS}}` (`on` or `off`), `{{CONTEXT_ROWS}}` (one table row for
     each extra register), and `{{THEME_TAGS}}` (one table row for each theme tag).
4. Create one note in `Context\` for each extra register. Use the shape of the starter notes:
   frontmatter with `type: context` and `updated:`, a title, one paragraph, then a table.
5. Create the folders `Meetings\`, `People\`, `Projects\`, and `Accounts\` if it is on. If the
   vault already uses one of these names for another purpose, choose another name with the user.
   Then change the name everywhere in the copied `AGENTS.md` and `_scribe\treatment.md`.
6. Check that no placeholder stays in the copied files. Do not change any other file of the
   vault: Obsidian templates use `{{` too.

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
- **Update Scribe.** Wait for the recording and transcription to finish. Quit Scribe, then repeat phase 3.
  Setup keeps the config. It does not stop running processes.
- **Uninstall:** run `install.ps1 -Uninstall` from the package folder. It keeps the
  recordings, the transcripts, the config and the vault.

## Role catalog

These are starting points. Adapt them to the answers of the interview. Each configuration uses
the three base registers: Glossary, Open questions, To-do.

| Role | Extra registers | Accounts | Example theme tags |
|---|---|---|---|
| Sales, account manager | Pipeline (deals: stage, amount, next step), Offers (what you sell) | On | `sales`, `offer`, `pricing`, `competition`, `contract`, `renewal` |
| Consultant, freelancer | Engagements (client, scope, dates), Deliverables | On | `scoping`, `delivery`, `risk`, `billing`, `method` |
| Manager, team lead | Org map (roles, reporting lines), Decision log, One-to-one topics | Off | `team`, `hiring`, `performance`, `budget`, `priorities`, `process` |
| Project or product manager | Decision log, Risk register, Roadmap | Off | `scope`, `planning`, `risk`, `release`, `dependency`, `feedback` |
| Recruiter | Candidates (stage, role, next step), Open roles | Off | `sourcing`, `interview`, `offer`, `onboarding`, `market` |
| Founder, executive | Org map, Numbers (figures and their rules), Decision log, Power map (who decides) | Optional | `strategy`, `finance`, `org`, `fundraising`, `partners`, `hiring` |
| Engineer, IT | Systems inventory (owner, scope, status), Decision log | Off | `architecture`, `incident`, `security`, `infra`, `tooling` |

A register is one note in `Context\` that many meetings feed: a table or a list, not a story.
`treatment.md` gives the rules to create a new register later.
