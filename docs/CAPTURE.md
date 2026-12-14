# Capture app specification

`ScribeCapture.exe` records meetings and emits job folders. It does nothing else.

## Never trust a return code

A WASAPI stream can be created, started, and deliver silence forever. Windows reports no error
for a privacy setting that blocks the microphone or for a process that renders its audio
somewhere else. **Measure the samples.** The self-test does that:

```
ScribeCapture.exe --self-test in-person 10   microphone only
ScribeCapture.exe --self-test teams 20       microphone + Teams (play audio in a Teams test call)
```

The report (`%USERPROFILE%\.local\state\scribe\self-test\<time>\report.txt`) gives, for each
track: packets, seconds on disk, peak, RMS in dBFS, and `carries audio` (RMS at or above
-60 dBFS) or `is SILENT or nearly silent`. A second line gives what the aligner did: seconds
delivered, the lead-in before the first packet, the inserted silence, and the cut frames. On the
microphone, inserted silence above 2 % of the time after the first packet is a FAIL: the stream
lost packets.

## Starting a recording

Recording starts only when a human picks a mode (D-23). There is no automatic start.

| Menu item | Captured | Tracks | Roles |
|---|---|---|---|
| **Teams meeting** | the first `[capture].quick` app that runs | mic + process tree | `mic`, `sys` |
| **In person meeting** | nothing | mic | `single` |
| **Other ▸** | the app that the user picks | mic + process tree | `mic`, `sys` |

**Nothing refuses.** If Teams does not run, or if the process capture cannot start, the app
records the microphone only and writes the reason into the job notes.

## Capture

- **Microphone:** default input device ("Default Device" in Sound settings), WASAPI shared mode,
  event-driven, 48 kHz float requested with `AUTOCONVERTPCM`, mono.
- **Meeting audio:** `ActivateAudioInterfaceAsync` on `VAD\Process_Loopback` with
  `PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE` (W-02), 48 kHz float stereo, mixed to mono.
  Needs Windows build 20348 or later. An older build records the microphone only.
- **Alignment:** W-01. Both tracks start at the same origin and end at the same stop time.
  A packet with no valid timestamp gets a position from the packets that arrived with it: the
  last one ends at the arrival time, and each one starts where the next one minus its length
  starts. A microphone gap longer than 60 s (sleep, a dead device) stops the stream instead of
  a fill of hours of zeros. The meeting-app track has no gap limit of its own (the far end can be
  quiet for long), but a packet more than 30 s past the end of the microphone track is refused,
  and at the stop both tracks are cut to the same end.
- **Format:** 16-bit PCM WAV, written incrementally. The header is updated every 5 s of audio, so
  a crash loses at most the last seconds.

## Watchdog (every 5 s)

The watchdog uses a monotonic clock: a wall clock that steps (sleep, a time correction) gives no
false stall.

- Estimate remaining time from free space on the recording volume and the rate of all open tracks.
  Allow 64 MiB for finalization. Warn once at ten minutes and once at two minutes.
- No new microphone frames for 20 s (device removed) → finalize the job and notify.
- An error on the microphone stream (disk full, device error, a gap) → finalize what is on disk.
  The stop always closes the files and makes the app idle, even when the padding at the end fails.
  Stop, Quit and the panic shortcut keep working.
- An error on the meeting-app stream → notify once ("Lost the meeting audio"). The microphone
  keeps recording: the room is still worth having.
- No sample above zero from the meeting app for 2 min → notify once ("Lost the meeting audio").
- The computer goes to sleep → stop and save before the suspend.

## Finalization

- A clean stop below `min_duration_s` discards the recording (a misfire, not a meeting). The length comes from the
  performance counter, not from the wall clock: a clock step never deletes a meeting.
- A capture thread that does not stop within 10 s → no job. The folder stays in `.tmp/`, and
  recovery finalizes it once its files are quiet.
- A silent track, a `sys` track with no packet, or a peak above 1.0 → a note in `meta.json` and a
  notification. The job is still emitted: half a meeting is better than none.
- Close devices and hide REC before the background save. Snapshot the language and capture details at stop.
  The save computes hashes, writes `meta.json` and moves the job into `inbox/`.
  A new recording can start during the save. Quit waits for pending saves.

## Crash recovery

At start and every 10 minutes while it does not record, the app examines the folders in `.tmp/`.

- The app writes a separate request at `.tmp/.discard-<job-id>` before it deletes files.
  The request survives a partial deletion. The worker skips marked jobs and checks again after it claims a job.
  Recovery retries a queued discard if a file lock blocked the first move.
- A folder with the tombstone `.scribe-capture-discarded` is a discard that a file in use stopped.
  Recovery deletes it, before any other check. It never becomes a job, even if its owner marker
  stayed.
- Recovery handles only the other folders that have the owner marker (`.scribe-capture-owner`).
  Those come next:

- A folder with a `meta.json` whose SHA-256 values match its tracks is a finished job whose move
  into `inbox/` failed (for example, Defender held a file). Recovery only moves it, so the
  declared language, the notes and the exact times stay. This check comes before the 60 s rule.
- Wait until every track has been quiet for 60 seconds. Only discard if all known tracks are measurable
  and the longest is shorter than `min_duration_s`. Keep ambiguous audio for review. Otherwise recovery
  repairs the WAV headers, reads the format from the files, and writes
  `time_source: "derived-from-mtime"` and `language_source: "default"`. A damaged `sys.wav` goes
  to `.tmp/<job>.sys.damaged.wav`; the job continues with the microphone, as role `single`.
  A `sys.wav` that another process holds open is not damaged: the pass fails and tries again.
- A folder with no primary track but other audio stays in `.tmp/` for a human: never delete audio.


## Recording state file (contract with the worker)

`%USERPROFILE%\.local\state\scribe\recording.json`:

```json
{ "job_id": "<current job>", "recording": true, "updated_at": "<ISO 8601 UTC>" }
```

Written before the microphone starts and at stop, refreshed every `heartbeat_s` (30 s) while recording, atomically.
The worker treats a file older than `recording_state_ttl_s` (300 s) as "not recording".

## User interface

1. **The recording state is unambiguous (W-03).** Grey ring when idle, red disc when recording,
   and a red "● REC mm:ss" box always on top while recording.
2. **Panic shortcut:** Ctrl+Alt+Shift+D stops and deletes the recording, with no job. The
   tombstone goes in first, so a partial delete never becomes a job. If a file is in use, the
   notification says so: it never says "Nothing was saved" while audio remains.
   "Stop and discard" asks first. If the recording stops and is saved while the question is open
   (sleep, the watchdog), a "yes" withdraws that job from `inbox/`. If the pipeline has already
   claimed it, the notification says so.
3. **Menu:** the start items while idle; "Stop and save" and "Stop and discard" while recording.
   "Language" in both states (W-08): the language at the stop of the recording goes into the job.
4. **Start at login:** on by default after the first run; the menu turns it off, and the app
   never turns it on again after that (D-22).
5. Sign-out or shutdown during a recording: the app saves the recording when the session really
   ends (`SessionEnded`). Another app can still cancel a shutdown at `SessionEnding`, and the
   meeting then goes on. If Windows ends the app before the job is complete, recovery finishes it.
6. The red "REC Starting" box appears before the microphone opens. The menu offers
   "Cancel and discard" while the device threads start. A cancellation writes the discard
   request before cleanup and keeps the recording state active until startup has stopped.
   If meeting audio fails, the same microphone stays open. A Teams self-test still fails
   when it cannot open meeting audio.
7. "Open the transcripts folder" opens the configured vault subfolder that contains the
   year folders. The menu reports a missing folder without creating it.

## Known-unverified claims (VERIFY)

Written from documentation, not yet measured on a real PC. Confirm each one and record the
result here, including a negative result.

- [ ] Start a second recording during a long save. Verify the REC indicator and recording state file.
- [ ] Check the two disk warnings on a test volume. Verify that Quit waits for the last save.
- [ ] Use a slow meeting device. Verify that the indicator is visible before the first
      microphone packet. Cancel from the menu and repeat with the panic shortcut.
      Verify that no job appears, including after a restart.
- [ ] Disconnect the meeting device at startup. Verify a continuous microphone recording
      with one single track. Test sleep and quit during a slow start.
- [ ] Open a custom transcript subfolder with spaces before and after the first note.
- [ ] Check that setup and capture reject a vault linked to the audio folders through a junction.
- [ ] Check log rotation on Windows with a log viewer open. A recording must continue.
- [ ] With an open file in the queue, a discard stays pending until recovery deletes it.
- [ ] During a call, setup returns without changing files or stopping capture.
- [ ] Start a call while Whisper runs. Check that the worker stops the tool and resumes after the call.
- [ ] The audio of a new Teams call comes from a descendant of the root `ms-teams.exe` (W-02).
- [ ] `pu64QPCPosition` is valid on the process loopback stream (W-01). Self-test line
      "packets with an estimated timestamp" should be 0.
- [ ] Float 48 kHz is accepted by both streams. Self-test line "formats".
- [ ] The microphone privacy switch gives silence, not an error, when it is off.
- [ ] The tracks of a real call are aligned: a clap is at the same time in `mic.wav` and `sys.wav`.
- [ ] The REC box stays above a full-screen Teams window.
- [ ] Headset unplugged during a recording: the watchdog finalizes the job after 20 s.
- [ ] Sleep during a recording: the app stops and saves before the suspend. The performance
      counter is believed to advance during sleep; the 60 s gap limit is the backstop.
- [ ] `SessionEnded` leaves enough time to finalize a one-hour job (the SHA-256 of two files).
- [ ] Teams classic (`Teams.exe`) is retired; confirm that no supported user still runs it.

## Definition of done

Not "it compiles" and not "it produced a file". All of:

- [ ] Both self-tests pass on a real PC.
- [ ] A real Teams call gives a note with both sides, correctly labelled Me and Them.
- [ ] An in-person meeting gives a note with speaker labels (role `single`).
- [ ] A crash during a recording (end the process in Task Manager) gives a recovered job.
