# Decisions

Decisions specific to the Windows version. The pipeline keeps the decisions of the macOS
version: see [INHERITED-DECISIONS.md](INHERITED-DECISIONS.md) for the `D-xx` numbers that the
code cites. Do not change a settled decision without new evidence. If you think one is wrong,
say so and cite the evidence.

### W-01 — Each packet goes to its position on the shared clock (2026-12-11)

**Context.** On macOS, one aggregate device delivers the microphone and the meeting audio in
one callback, so the tracks are aligned by construction. On Windows they are two WASAPI
streams. The process loopback delivers **no packet** while the meeting app renders nothing,
and each device has its own clock.

**Decision.** `TimelineAligner` places each packet at the frame that its performance-counter
timestamp gives (`IAudioCaptureClient::GetBuffer`, `pu64QPCPosition`). A gap becomes silence.
An advance of more than 20 ms is cut. At stop, both tracks are padded to the same end. When a
packet has no valid timestamp, the arrival time minus the packet length replaces it.

**Why.** Appending packets would delete the silences of the far end and move its speech earlier.
The merge stage sorts segments by time, so the transcript would put the far end's lines in the
wrong place. A drift under 20 ms is below the resolution of the transcript.

**Status.** Unit-tested (`TimelineAlignerTests`, `AlignedTrackTests`). **VERIFY** on a real
call: that `pu64QPCPosition` is valid for the process loopback stream. The self-test reports the
number of packets with an estimated timestamp.

### W-02 — Capture the process TREE of the meeting app (2026-12-11)

**Decision.** Process loopback uses `PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE` on the
root process of the app: the first process of that name whose parent has another name.

**Why.** Meeting apps render audio in helper processes. On macOS this is the bundle-family
problem. New Teams (`ms-teams.exe`) uses WebView2 child processes. The tree mode includes them
without a list of helper names.

**Status.** **VERIFY** that the audio of a new Teams call comes from a descendant of the root
`ms-teams.exe`. If it does not, the self-test shows a silent `sys` track.

### W-03 — A floating "REC" box, not only the notification-area icon (2026-12-11)

**Decision.** While it records, the app shows a small red "● REC mm:ss" window, always on top,
above the taskbar. It never takes the focus. The icon also changes from a grey ring to a red disc.

**Why.** Hard invariant: the user must always know the recording state without thinking.
Windows puts new notification-area icons in the hidden overflow by default. An icon alone does
not meet the invariant.

### W-04 — The app starts the worker; no service and no scheduled task (2026-12-11)

**Decision.** `WorkerSupervisor` starts `scribe worker` with no window: after a job, at app start,
and every 10 minutes.

**Why.** It is the equivalent of the launchd agent (WatchPaths on `inbox/` plus a 10-minute
interval) with no administrator right and no extra component to install or to forget.
The worker lock prevents two runs. The worker reads `recording.json`, so it never transcribes
during a meeting.

### W-05 — Per-user install from a script, models downloaded and checked (2026-12-11)

**Decision.** `install.ps1` installs into `%LOCALAPPDATA%\Scribe` with no administrator right. It
downloads uv, a private Python, whisper.cpp, ffmpeg and the models, and checks each pinned
SHA-256. The package is a zip from CI.

**Why.** Users on managed PCs often have no administrator right. A signed
MSI is the next step, not the first one. The models (1.6 GB) are too large for the package.

**Closed (2026-12-11).** The titanet model has no published digest. Its SHA-256 is pinned from two independent downloads that gave the same value (the Windows CI and a macOS machine).

### W-06 — The pipeline is a copy, not a shared dependency (2026-12-11)

**Decision.** `pipeline/` is a copy of the macOS project's pipeline, made portable.

**Why.** The macOS version is not published, and this one is open source: it must build and
test on its own. **Cost:** a fix in one copy must be applied to the other by hand.

### W-07 — The capture app writes Int16 at 48 kHz mono, and measures the peak before the clamp (2026-12-11)

**Decision.** The app asks WASAPI for float samples, measures the peak, then writes 16-bit PCM.
A peak above 1.0 goes into the job notes (as D-24 on macOS).

**Why.** Float shows an overload that Int16 hides. Int16 keeps a one-hour meeting at about
350 MB, and the 4 GB RIFF limit at 12 hours. Mono is enough: the pipeline mixes to mono anyway.

### W-08 — The user declares the meeting language in the menu (2026-12-11)

**Context.** On macOS the pipeline measures the language before it pins it (D-20, D-28). The
probe runs the Apple speech engine, which does not exist on Windows. The copy of the pipeline
has no detector: a job with `language_source: "default"` keeps the default language, and the
note is marked `language_uncertain: true`. With the language pinned to French, whisper turns an
English meeting into French text, and the crosstalk suppression (D-25) cannot match the lines.

**Decision.** The menu has a "Language" item with the languages of `[transcribe.locales]`. The
app writes the language that the menu shows at the STOP of the recording, with
`language_source: "user"`. The choice is kept in `language.txt` in the state folder. The
"Recording started" notification names the language, so a wrong choice is visible at once.
A recovered job writes `"default"`: nobody can say which language the menu showed.

**Why.** It follows the rule of D-23: the mode is declared, never inferred. A wrong declaration
is visible in the menu and in the notification. A silent guess is not.

**Open.** A probe based on whisper.cpp (`--detect-language`) can replace the declaration. It
needs a calibration on real meetings before it may pin a language.

### W-09 — An AI assistant installs Scribe, and the note treatment is a kit (2026-12-11)

**Context.** Users install Scribe on their own PCs, often without help. Scribe writes raw
transcripts only (D-05). Organized notes need judgment about the user's job, and an AI
assistant writes them well when it follows a written procedure in the vault.

**Decision.** `docs/AGENT-SETUP.md` is a procedure for an AI assistant: check the PC, ask the
install questions, run `install.ps1` with parameters, test, then configure the treatment if the
user wants it. `AGENTS.md` at the root points to it. The package carries `vault-kit/`: the
vault instructions, `_scribe/treatment.md` with placeholders, and three starter registers. The
assistant fills the placeholders from an interview about the user's job.

**Why.** `install.ps1` stays the only install logic: the assistant only passes parameters. The
treatment stays outside Scribe, so Scribe keeps its rule that no text leaves the PC. The user
chooses the treatment, and the guide tells the user that the text then goes to the provider of
the assistant.
