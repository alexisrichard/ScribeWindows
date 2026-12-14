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
    private DiskBudget _disk = new();
    private readonly HashSet<string> _saving = [];
    private readonly HashSet<string> _discardAfterSave = [];
    private bool _recovering;
    public bool IsSaving => _saving.Count > 0 || _recovering;
    public bool IsClosing { get; set; }

    private string? _staging;
    private string? _jobId;
    private CaptureTarget? _target;
    private string? _startupNote;
    private bool _stateCleared;
    private CancellationTokenSource? _startup;
    private DateTimeOffset _startingAt;
    private bool _discardStartup;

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
            Log.Warn($"cannot save the language choice: {ex.GetType().Name}");
        }
        Language = code;
        Log.Info($"meeting language set to {code}");
        StateChanged?.Invoke();
    }

    /// <summary>Raised after every start and stop. The tray icon and the indicator follow it.</summary>
    public event Action? StateChanged;

    /// <summary>Raised after a job lands in inbox/. The worker supervisor starts the pipeline.</summary>
    public event Action? JobQueued;

    public bool IsStarting => _startup is not null;
    public bool IsCancelling => _startup?.IsCancellationRequested == true;
    public bool IsRecording => IsStarting || _engine.IsRunning;

    /// <summary>The job that records now, or null. The discard confirmation keeps it.</summary>
    public string? CurrentJobId => IsRecording ? _jobId : null;
    public DateTimeOffset? Since => IsStarting ? _startingAt : IsRecording ? _engine.StartedAt : null;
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

    // Menu event entry point. All transitions run on the UI thread. The engine
    // owns the device waits and releases the streams before a cancelled start returns.
    private async void Begin(CaptureTarget? target, string label, string? startupNote)
    {
        if (IsRecording || IsClosing) return;
        using var startup = new CancellationTokenSource();
        _startup = startup;
        _startingAt = DateTimeOffset.UtcNow;
        _discardStartup = false;
        ModeLabel = label;
        try
        {
            (_staging, _jobId) = JobWriter.MakeStaging(_config, _startingAt);
            WriteState(recording: true);
            _heartbeat.Start();
            StateChanged?.Invoke();
            await _engine.StartAsync(_staging, target, _startingAt, startup.Token,
                                     allowMicrophoneOnly: true);
        }
        catch (Exception ex) when (!startup.IsCancellationRequested)
        {
            _startup = null;
            StopTimers();
            Fail(ex);
            return;
        }
        catch (Exception) when (startup.IsCancellationRequested)
        {
            // Cancellation can also interrupt an activation that is already failing.
        }

        if (startup.IsCancellationRequested)
        {
            await FinishCancelledStart();
            return;
        }
        _startup = null;
        if (target is not null && _engine.IsMicOnly)
        {
            startupNote = $"Capture of {target.ProcessName} failed. Microphone only.";
            target = null;
        }
        _target = target;
        _startupNote = startupNote;
        _monitor = new ProgressMonitor(hasSys: target is not null);
        _disk = new DiskBudget();
        _watchdog.Start();
        Log.Info($"recording {_jobId}: {label}, target {target?.ProcessName ?? "none (microphone only)"}");
        StateChanged?.Invoke();
        _notify(new("Recording started",
            $"{startupNote ?? label}. Language: {LanguageChoice.DisplayName(Language)} (change it in the menu if it is wrong)."));
    }

    private void CancelStartup(bool discard)
    {
        if (_startup is null) return;
        if (discard && !_discardStartup)
        {
            _discardStartup = true;
            if (_staging is not null) JobWriter.RequestDiscard(_staging);
        }
        _startup.Cancel();
        StateChanged?.Invoke();
    }

    private async Task FinishCancelledStart()
    {
        try
        {
            // Cancellation may arrive after the devices opened but before the
            // continuation ran. Stop this engine before allowing a new recording.
            if (_engine.IsRunning) await Task.Run(() => _engine.Stop());
            if (_discardStartup && _staging is { } folder)
            {
                var result = await Task.Run(() => JobWriter.DeleteCapture(folder));
                ReportDiscard(result, _jobId!);
            }
            else
            {
                // A suspend or shutdown is not a request to discard audio.
                Log.Info("startup interrupted, leaving partial capture for recovery");
            }
        }
        catch (Exception ex)
        {
            Log.Error($"startup cleanup failed: {ex.GetType().Name}");
            _notify(new("Check recording", "Scribe could not confirm cleanup. Check the jobs folder."));
        }
        finally
        {
            StopTimers();
            WriteState(recording: false);
            _startup = null;
            Reset();
        }
    }

    private void Fail(Exception ex)
    {
        WriteState(recording: false);
        Log.Error($"capture did not start: {ex.GetType().Name}");
        Discard();
        _notify(new("Recording did not start", ex.Message));
        StateChanged?.Invoke();
    }

    /// <returns>True if the staging folder is gone.</returns>
    private bool Discard()
    {
        bool gone = _staging is null || JobWriter.Discard(_staging);
        if (!gone) Log.Warn("could not confirm deletion of the staging folder");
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
        if (IsStarting)
        {
            CancelStartup(discard: false);
            return;
        }
        if (!IsRecording || _staging is null || _jobId is null) return;
        try
        {
            StopCore(reason);
        }
        catch (Exception ex)
        {
            Log.Error($"stop failed: {ex.GetType().Name}");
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
        if (result.Seconds < _config.MinDurationS && result.WriteError is null)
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
        _ = SaveAsync(_staging!, _jobId!, result, _target, notes, JobLanguage.Declared(Language), reason);
    }

    // Snapshot everything at stop. The next recording owns the engine and worker gate.
    private async Task SaveAsync(string folder, string id, CaptureResult result, CaptureTarget? target,
                                 List<string> notes, JobLanguage language, string? reason)
    {
        _saving.Add(id);
        try
        {
            await Task.Run(() => JobWriter.Finalize(_config, folder, id, result, target?.ProcessName,
                                                     target?.AppName, notes, language));
            if (_discardAfterSave.Contains(id)) return;
            Log.Info($"job emitted: {id}");
            _notify(new(reason is null ? "Meeting captured" : "Recording stopped and saved",
                (reason is null ? "" : reason + ". ") + $"{result.Seconds / 60:0} min queued for transcription."));
            JobQueued?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Error($"failed to emit job {id}: {ex.GetType().Name}");
            if (!_discardAfterSave.Contains(id))
                _notify(new("Could not queue the recording", "Scribe tries again in 10 minutes."));
        }
        finally
        {
            if (_discardAfterSave.Remove(id))
                ReportDiscard(JobWriter.Withdraw(_config, id), id);
            _saving.Remove(id);
            StateChanged?.Invoke();
        }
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
            if (_saving.Contains(expectedJobId))
            {
                _discardAfterSave.Add(expectedJobId);
                JobWriter.RequestDiscard(Path.Combine(_config.Tmp, expectedJobId));
                return;
            }
            ReportDiscard(JobWriter.Withdraw(_config, expectedJobId), expectedJobId);
            return;
        }
        if (!IsRecording) return;
        if (IsStarting)
        {
            CancelStartup(discard: true);
            return;
        }
        var id = _jobId!;
        var result = JobWriter.DiscardResult.Failed;
        try
        {
            StopTimers();
            _engine.Stop();
            result = JobWriter.DeleteCapture(_staging!);
        }
        catch (Exception ex)
        {
            Log.Error($"discard failed: {ex.GetType().Name}");
        }
        finally
        {
            WriteState(recording: false);
            Reset();
        }
        ReportDiscard(result, id);
    }

    private void ReportDiscard(JobWriter.DiscardResult result, string id)
    {
        Log.Info($"discard {id}: {result}");
        _notify(result switch
        {
            JobWriter.DiscardResult.Deleted => new("Recording discarded", "Scribe deleted the recording."),
            JobWriter.DiscardResult.Pending => new("Deletion pending",
                "Files remain. Scribe will try again when idle."),
            JobWriter.DiscardResult.AlreadyClaimed => new("Recording NOT deleted",
                $"The pipeline already took {id}. Check the recording and its transcript."),
            _ => new("Deletion not confirmed",
                $"Scribe cannot confirm deletion of {id}. Check the jobs folder before restarting.")
        });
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
    public async void RecoverOrphans()
    {
        if (IsRecording || IsSaving || IsClosing) return;
        _recovering = true;
        List<Recovery.Outcome> outcomes;
        try
        {
            // Only recover folders that existed before a new recording could start.
            var candidates = Directory.Exists(_config.Tmp)
                ? Directory.GetDirectories(_config.Tmp).Select(p => Path.GetFileName(p)).ToHashSet()
                : new HashSet<string>();
            outcomes = await Task.Run(() => Recovery.RecoverOrphans(_config, DateTimeOffset.UtcNow,
                                                                      candidates: candidates));
        }
        catch (Exception ex)
        {
            Log.Error($"recovery failed: {ex.GetType().Name}");
            return;
        }
        finally
        {
            _recovering = false;
            StateChanged?.Invoke();
        }
        if (IsClosing) return;
        foreach (var outcome in outcomes)
        {
            if (outcome.Action != "skipped") Log.Info($"recovery {outcome.JobId}: {outcome.Action}");
            if (outcome.Action is "recovered" or "moved")
            {
                _notify(new("Recovered a recording",
                    $"{outcome.JobId} is now queued for transcription. {outcome.Detail}".TrimEnd()));
                JobQueued?.Invoke();
            }
            else if (outcome.Action is "failed" or "left" && _reported.Add(outcome.JobId))
            {
                // Once per app session: this runs every 10 minutes.
                _notify(new("A recording needs attention", $"{outcome.JobId}: {outcome.Detail}"));
            }
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out long available,
                                                  out long total, out long free);

    private void CheckProgress()
    {
        if (!IsRecording || _monitor is null) return;
        if (_staging is not null && GetDiskFreeSpaceEx(_staging, out long available, out _, out _)
            && _disk.Check(available, WasapiStream.SampleRate * 2L * (_engine.IsMicOnly ? 1 : 2)) is int minutes)
        {
            string estimate = minutes == 0 ? "Less than one minute" : $"About {minutes} min";
            _notify(new("Low disk space", $"{estimate} of recording left. Free space or stop and save."));
        }
        string? micError = _engine.MicError, sysError = _engine.SysError;
        var verdict = _monitor.Check(TimeSpan.FromMilliseconds(Environment.TickCount64),
                                     _engine.PrimaryFrames, _engine.SysWindowPeak, micError, sysError);
        _engine.ResetSysWindowPeak();
        switch (verdict)
        {
            case ProgressMonitor.Verdict.WarnSysLost when sysError is not null:
                Log.Error("meeting audio lost");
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
                Log.Error("microphone error, stopping capture");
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
            Log.Error($"cannot write recording state: {ex.GetType().Name}");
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
