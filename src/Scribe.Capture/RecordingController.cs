using System.Globalization;
using Scribe.Capture.Audio;
using Scribe.Core;
using Timer = System.Windows.Forms.Timer;

namespace Scribe.Capture;

/// <summary>
/// Owns the recording life cycle: the three modes (D-23), recording.json (the worker gate),
/// the watchdog, finalization into inbox/, the panic discard, and crash recovery.
/// All calls come from the UI thread.
/// </summary>
internal sealed class RecordingController : IDisposable
{
    private readonly ScribeConfig _config;
    private readonly Action<UserNotice> _notify;
    private readonly CaptureEngine _engine = new();
    private readonly Timer _heartbeat = new();
    private readonly Timer _watchdog = new() { Interval = 5000 };
    private ProgressMonitor? _monitor;
    private string? _staging;
    private string? _jobId;
    private CaptureTarget? _target;
    private string? _startupNote;
    private bool _stateCleared;

    public RecordingController(ScribeConfig config, Action<UserNotice> notify)
    {
        _config = config;
        _notify = notify;
        _heartbeat.Interval = (int)Math.Clamp(config.HeartbeatS * 1000, 5_000, 60_000);
        _heartbeat.Tick += (_, _) => WriteState(recording: true);
        _watchdog.Tick += (_, _) => CheckProgress();
        Language = LanguageChoice.Load(config);
    }

    /// <summary>
    /// The declared meeting language (W-08). The value at STOP goes into the job, so the user
    /// can correct it during the meeting.
    /// </summary>
    public string Language { get; private set; }

    public void SetLanguage(string code)
    {
        try
        {
            LanguageChoice.Save(_config, code);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"cannot save the language choice: {ex.Message}");
        }
        Language = code;
        Log.Info($"meeting language set to {code}");
        StateChanged?.Invoke();
    }

    /// <summary>Raised after every start and stop. The tray icon and the indicator follow it.</summary>
    public event Action? StateChanged;

    /// <summary>Raised after a job lands in inbox/. The worker supervisor starts the pipeline.</summary>
    public event Action? JobQueued;

    public bool IsRecording => _engine.IsRunning;

    /// <summary>The job that records now, or null. The discard confirmation keeps it.</summary>
    public string? CurrentJobId => IsRecording ? _jobId : null;
    public DateTimeOffset? Since => IsRecording ? _engine.StartedAt : null;
    public string ModeLabel { get; private set; } = "";

    /// <summary>"Teams meeting": the first quick-list app that runs. Never refuses (D-23).</summary>
    public void StartQuick()
    {
        var target = ProcessCatalog.FindQuick(_config.Quick, _config.Blocklist);
        if (target is null)
        {
            Begin(null, "Teams meeting",
                  $"Teams meeting chosen, but none of {string.Join(", ", _config.Quick)} was running: microphone only");
            return;
        }
        Begin(target, "Teams meeting", null);
    }

    public void StartInPerson() => Begin(null, "In person meeting", null);

    public void StartApp(CaptureTarget target) => Begin(target, target.AppName, null);

    private void Begin(CaptureTarget? target, string label, string? startupNote)
    {
        if (IsRecording) return;
        try
        {
            StartEngine(target);
        }
        catch (Exception ex) when (target is not null)
        {
            // Nothing may refuse: if the app's audio cannot be captured, record the room.
            Log.Error($"system audio capture failed for {target.ProcessName}: {ex.Message}");
            Discard();
            startupNote = $"capture of {target.ProcessName} failed ({ex.Message}): microphone only";
            target = null;
            try
            {
                StartEngine(null);
            }
            catch (Exception inner)
            {
                Fail(inner);
                return;
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
            return;
        }

        _target = target;
        _startupNote = startupNote;
        ModeLabel = label;
        _monitor = new ProgressMonitor(hasSys: target is not null);
        WriteState(recording: true);
        _heartbeat.Start();
        _watchdog.Start();
        Log.Info($"recording {_jobId}: {label}, target {target?.ProcessName ?? "none (microphone only)"}");
        _notify(new("Recording started",
            $"{startupNote ?? label}. Language: {LanguageChoice.DisplayName(Language)} (change it in the menu if it is wrong)."));
        StateChanged?.Invoke();
    }

    private void StartEngine(CaptureTarget? target)
    {
        (_staging, _jobId) = JobWriter.MakeStaging(_config, DateTimeOffset.UtcNow);
        _engine.Start(_staging, target);
    }

    private void Fail(Exception ex)
    {
        Log.Error($"capture did not start: {ex}");
        Discard();
        _notify(new("Recording did not start", ex.Message));
        StateChanged?.Invoke();
    }

    /// <returns>True if the staging folder is gone.</returns>
    private bool Discard()
    {
        bool gone = _staging is null || JobWriter.Discard(_staging);
        if (!gone) Log.Warn($"{_staging} is not fully deleted; recovery deletes it later");
        _staging = null;
        _jobId = null;
        return gone;
    }

    /// <summary>
    /// Normal end: finalize into inbox/ if the recording is long enough to be a meeting.
    /// <paramref name="reason"/> says why the app stopped on its own (null for the user's STOP).
    /// The controller is idle afterwards in every case, even after an error: STOP, QUIT and the
    /// panic shortcut must keep working.
    /// </summary>
    public void Stop(string? reason = null)
    {
        if (!IsRecording || _staging is null || _jobId is null) return;
        try
        {
            StopCore(reason);
        }
        catch (Exception ex)
        {
            Log.Error($"stop failed: {ex}");
            _notify(new("Problem while stopping the recording",
                $"{ex.Message}. The audio stays in the jobs folder; Scribe tries again later."));
        }
        finally
        {
            // Once per stop: a second failed write gives a second alarm for one problem.
            if (!_stateCleared) WriteState(recording: false);
            Reset();
        }
    }

    private void StopCore(string? reason)
    {
        _stateCleared = false;
        StopTimers();
        var (result, formats, estimated, placements) = _engine.Stop();
        // Before JobQueued starts the worker: a worker that still reads "recording" defers the job.
        WriteState(recording: false);
        _stateCleared = true;
        Log.Info(string.Format(CultureInfo.InvariantCulture,
            "capture stopped: {0:0.0} s, {1}, {2} estimated timestamps, peaks {3}; {4}{5}",
            result.Seconds, formats, estimated,
            string.Join(", ", result.Tracks.Select(t => $"{t.Role} {t.Peak:0.0000} ({t.Packets} packets)")),
            string.Join("; ", placements), result.WriteError is null ? "" : $"; errors: {result.WriteError}"));

        if (!result.Complete)
        {
            // A capture thread still runs: its file can change. Do not emit a job from it.
            // Recovery finalizes the folder once the files are quiet.
            _notify(new("Recording saved for later",
                "A capture thread did not stop. Scribe finalizes the recording at its next check."));
            return;
        }

        // The monotonic length decides: a wall clock that stepped back must not delete a meeting.
        if (result.Seconds < _config.MinDurationS)
        {
            Log.Info($"discarding {result.Seconds:0.0} s capture (below {_config.MinDurationS} s)");
            Discard();   // a leftover carries the tombstone: recovery deletes it
            if (reason is not null)
                _notify(new("Recording stopped", $"{reason}. It was shorter than {_config.MinDurationS} s, so Scribe did not keep it."));
            return;
        }

        var (notes, notices) = CaptureReview.Review(result, _startupNote);
        if (reason is not null) notes.Add($"stopped by the app: {reason}");
        foreach (var notice in notices) _notify(notice);
        try
        {
            JobWriter.Finalize(_config, _staging!, _jobId!, result, _target?.ProcessName,
                               _target?.AppName, notes, JobLanguage.Declared(Language));
        }
        catch (Exception ex)
        {
            // The audio stays in .tmp/ with its owner marker. If meta.json was written, recovery
            // only finishes the move and keeps the declared language.
            Log.Error($"failed to emit job {_jobId}: {ex}");
            _notify(new("Could not queue the recording", $"{ex.Message}. Scribe tries again in 10 minutes."));
            return;
        }
        Log.Info($"job emitted: {_jobId}");
        _notify(new(reason is null ? "Meeting captured" : "Recording stopped and saved",
            (reason is null ? "" : reason + ". ") + $"{result.Seconds / 60:0} min queued for transcription."));
        JobQueued?.Invoke();
    }

    /// <summary>
    /// Panic path: stop now, delete everything, produce no job. Tells the truth if the delete fails.
    /// <paramref name="expectedJobId"/> is the job that recorded when the confirmation opened.
    /// The confirmation is a modal loop: sleep, the watchdog or a sign-out can stop and SAVE the
    /// recording while it is open. A "yes" then goes to that saved job, never to nothing.
    /// </summary>
    public void DiscardRecording(string? expectedJobId = null)
    {
        if (expectedJobId is not null && (!IsRecording || _jobId != expectedJobId))
        {
            WithdrawSaved(expectedJobId);
            return;
        }
        if (!IsRecording) return;
        bool gone = false;
        try
        {
            StopTimers();
            _engine.Stop();
            gone = Discard();
        }
        catch (Exception ex)
        {
            Log.Error($"discard failed: {ex}");
        }
        finally
        {
            WriteState(recording: false);
            Reset();
        }
        Log.Info(gone ? "recording discarded by the user" : "recording discard incomplete");
        _notify(gone
            ? new("Recording discarded", "Nothing was saved.")
            : new("Recording NOT fully deleted",
                  "A file was in use. Scribe deletes it at its next check, and it never becomes a transcript."));
    }

    /// <summary>
    /// Deletes a job that stopped and was saved while the user confirmed its discard. The worker
    /// claims a job with a rename out of inbox/; this method also uses a rename, so only one of
    /// the two can win. If the worker won, the method says so: it never claims a delete that
    /// did not happen.
    /// </summary>
    private void WithdrawSaved(string jobId)
    {
        Log.Info($"discard confirmed for {jobId}, which had already stopped");
        var staging = Path.Combine(_config.Tmp, jobId);
        try
        {
            if (!Directory.Exists(staging))
                FileOps.MoveDirectory(Path.Combine(_config.Inbox, jobId), staging);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var taken = new[] { "processing", "done", "failed" }
                .Any(state => Directory.Exists(Path.Combine(_config.JobsRoot, state, jobId)));
            Log.Warn($"cannot withdraw {jobId}: {ex.Message}");
            _notify(taken
                ? new("Recording NOT deleted",
                      $"It stopped and was saved while you confirmed, and the pipeline already has it ({jobId}). Delete its transcript by hand.")
                : new("Recording discarded", "It stopped while you confirmed and was too short to keep. Nothing was saved."));
            return;
        }
        bool gone = JobWriter.Discard(staging);
        _notify(gone
            ? new("Recording discarded", "It had stopped and was queued while you confirmed. Scribe removed it. Nothing was saved.")
            : new("Recording NOT fully deleted",
                  "A file was in use. Scribe deletes it at its next check, and it never becomes a transcript."));
    }

    /// <summary>The computer goes to sleep: a recording cannot continue, so save it now.</summary>
    public void OnSuspend()
    {
        if (IsRecording) Stop("the computer went to sleep");
    }

    private readonly HashSet<string> _reported = [];

    /// <summary>
    /// Finalizes recordings left in .tmp/ (a crash, a move that failed, a partial discard).
    /// The app calls it at start and every 10 minutes while it does not record.
    /// </summary>
    public void RecoverOrphans()
    {
        if (IsRecording) return;
        List<Recovery.Outcome> outcomes;
        try
        {
            outcomes = Recovery.RecoverOrphans(_config, DateTimeOffset.UtcNow, _staging);
        }
        catch (Exception ex)
        {
            Log.Error($"recovery failed: {ex}");
            return;
        }
        foreach (var outcome in outcomes)
        {
            if (outcome.Action != "skipped") Log.Info($"recovery {outcome.JobId}: {outcome.Action} {outcome.Detail}");
            if (outcome.Action is "recovered" or "moved")
            {
                _notify(new("Recovered a recording", $"{outcome.JobId} is now queued for transcription."));
                JobQueued?.Invoke();
            }
            else if (outcome.Action is "failed" or "left" && _reported.Add(outcome.JobId))
            {
                // Once per app session: this runs every 10 minutes.
                _notify(new("A recording needs attention", $"{outcome.JobId}: {outcome.Detail}"));
            }
        }
    }

    private void CheckProgress()
    {
        if (!IsRecording || _monitor is null) return;
        string? micError = _engine.MicError, sysError = _engine.SysError;
        var verdict = _monitor.Check(TimeSpan.FromMilliseconds(Environment.TickCount64),
                                     _engine.PrimaryFrames, _engine.SysWindowPeak, micError, sysError);
        _engine.ResetSysWindowPeak();
        switch (verdict)
        {
            case ProgressMonitor.Verdict.WarnSysLost when sysError is not null:
                Log.Error($"meeting audio lost: {sysError}");
                _notify(new("Lost the meeting audio",
                    "The capture of the meeting app stopped. The microphone keeps recording. "
                    + "To get both sides again, stop and start the recording."));
                break;
            case ProgressMonitor.Verdict.WarnSysLost:
                Log.Error("the meeting app has given no audio for 2 minutes");
                _notify(new("Lost the meeting audio",
                    "No audio from the meeting app for 2 minutes. If the call continues, stop and start the recording again."));
                break;
            case ProgressMonitor.Verdict.FinalizeStalled:
                Log.Error("no microphone audio for 20 s: input device gone? finalizing");
                Stop("no microphone audio for 20 seconds, possibly a device change");
                break;
            case ProgressMonitor.Verdict.FinalizeWriteError:
                Log.Error($"stopping capture: {micError}");
                Stop($"the recording failed ({micError})");
                break;
        }
    }

    private void WriteState(bool recording)
    {
        try
        {
            RecordingState.Write(_config.RecordingState, recording, recording ? _jobId : null,
                                 DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            // Without this file the worker can transcribe during a live meeting. Never fail silently.
            Log.Error($"cannot write recording state: {ex.Message}");
            _notify(new("Cannot signal the pipeline",
                "recording.json is not writable. Transcription can run during meetings."));
        }
    }

    private void StopTimers()
    {
        _heartbeat.Stop();
        _watchdog.Stop();
    }

    private void Reset()
    {
        _staging = null;
        _jobId = null;
        _target = null;
        _startupNote = null;
        _monitor = null;
        ModeLabel = "";
        StateChanged?.Invoke();
    }

    public void Dispose()
    {
        if (IsRecording) Stop("Scribe closed");
        _heartbeat.Dispose();
        _watchdog.Dispose();
    }
}
