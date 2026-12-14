using System.Diagnostics;
using Scribe.Core;
using Timer = System.Windows.Forms.Timer;

namespace Scribe.Capture;

/// <summary>
/// Starts the pipeline worker ("scribe worker"), with no window. This replaces the launchd agent
/// of the macOS version (WatchPaths on inbox/ plus a 600 s interval): the app starts the worker
/// after each new job, at app start, and every 10 minutes. The worker takes its own lock, so a
/// second start exits at once. The worker never transcribes during a recording: it reads
/// recording.json. The app also skips the start while it records, to keep the log clean.
/// </summary>
internal sealed class WorkerSupervisor : IDisposable
{
    private readonly ScribeConfig _config;
    private readonly Func<bool> _isRecording;
    private readonly Action<UserNotice> _notify;
    private readonly Timer _timer = new() { Interval = 10 * 60 * 1000 };
    private Process? _running;
    private bool _warnedMissing;
    private bool _warnedArchive;

    public WorkerSupervisor(ScribeConfig config, Func<bool> isRecording, Action<UserNotice> notify)
    {
        _config = config;
        _isRecording = isRecording;
        _notify = notify;
        _timer.Tick += (_, _) => Kick();
    }

    public void Start()
    {
        _timer.Start();
        Kick();
    }

    public void Kick()
    {
        bool pending = File.Exists(Path.Combine(_config.StateDir, "archive-check-pending"));
        if (pending && !_warnedArchive)
            _notify(new("Archive needs attention", "Check the archive. Scribe kept the local recordings."));
        _warnedArchive = pending;
        if (_isRecording()) return;
        if (_running is { HasExited: false }) return;
        _running?.Dispose();
        _running = null;

        var command = _config.ScribeCommand;
        if (command is null || !File.Exists(command))
        {
            if (!_warnedMissing)
            {
                _warnedMissing = true;
                Log.Error("pipeline not found: recordings are kept but not transcribed");
                _notify(new("Transcription is not set up",
                    "Recordings are kept but not transcribed. Run install.ps1 again."));
            }
            return;
        }
        try
        {
            var start = new ProcessStartInfo(command, "worker")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            _running = Process.Start(start);
            Log.Info($"worker started (pid {_running?.Id})");
        }
        catch (Exception ex)
        {
            Log.Error($"could not start the worker: {ex.GetType().Name}");
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        // The worker continues after the app quits: a job in progress resumes from progress.json anyway.
        _running?.Dispose();
    }
}
