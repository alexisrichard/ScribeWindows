using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using Microsoft.Win32;
using Scribe.Core;

namespace Scribe.Capture;

/// <summary>
/// The notification-area icon and its menu (D-23): three explicit start items while idle,
/// stop and discard while recording. The menu never offers an action that does nothing.
/// </summary>
internal sealed class TrayApp : ApplicationContext
{
    private readonly ScribeConfig _config;
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu = new();
    private readonly RecordingController _recorder;
    private readonly RecordingIndicator _indicator;
    private readonly PanicHotkey _hotkey;
    private readonly WorkerSupervisor _worker;
    private readonly Icon _idleIcon = DrawIcon(recording: false);
    private readonly Icon _recordingIcon = DrawIcon(recording: true);
    private readonly FileSystemWatcher? _failedWatcher;
    private readonly SynchronizationContext _ui;
    private bool _quitWhenIdle;
    private readonly System.Windows.Forms.Timer _recoveryTimer = new() { Interval = 10 * 60 * 1000 };

    public TrayApp(ScribeConfig config)
    {
        _config = config;
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _icon = new NotifyIcon { Icon = _idleIcon, Visible = true, ContextMenuStrip = _menu };
        _recorder = new RecordingController(config, Notify);
        _indicator = new RecordingIndicator(_menu);
        _worker = new WorkerSupervisor(config, () => _recorder.IsRecording, Notify);
        _hotkey = new PanicHotkey(() => _recorder.DiscardRecording());
        if (!_hotkey.Registered)
            Notify(new("Panic shortcut unavailable",
                $"{PanicHotkey.Description} is used by another app. Use the menu to discard a recording."));

        _menu.Opening += (_, _) => BuildMenu();
        _recorder.StateChanged += UpdateState;
        _recorder.JobQueued += _worker.Kick;
        SystemEvents.SessionEnded += OnSessionEnded;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        Directory.CreateDirectory(config.Failed);
        _failedWatcher = new FileSystemWatcher(config.Failed) { NotifyFilter = NotifyFilters.DirectoryName };
        _failedWatcher.Created += (_, e) => _ui.Post(_ => Notify(new("Transcription failed",
            $"{e.Name} needs a human. See the failed folder.")), null);
        _failedWatcher.EnableRaisingEvents = true;

        LoginItem.RegisterOnce(config);
        _recorder.RecoverOrphans();
        // A job whose move failed, or a partial discard, must not wait for the next login.
        _recoveryTimer.Tick += (_, _) => _recorder.RecoverOrphans();
        _recoveryTimer.Start();
        _worker.Start();
        UpdateState();
    }

    private void BuildMenu()
    {
        _menu.Items.Clear();
        if (_recorder.IsSaving)
            _menu.Items.Add(new ToolStripMenuItem("Saving recordings…") { Enabled = false });
        if (_recorder.IsStarting)
        {
            string status = _recorder.IsCancelling ? "Stopping" : "Starting";
            _menu.Items.Add(new ToolStripMenuItem($"{status}: {_recorder.ModeLabel}") { Enabled = false });
            if (!_recorder.IsCancelling)
                _menu.Items.Add($"Cancel and discard ({PanicHotkey.Description})", null, (_, _) => ConfirmDiscard());
        }
        else if (_recorder.IsRecording)
        {
            _menu.Items.Add(new ToolStripMenuItem($"Recording: {_recorder.ModeLabel}") { Enabled = false });
            _menu.Items.Add("Stop and save", null, (_, _) => _recorder.Stop());
            _menu.Items.Add($"Stop and discard ({PanicHotkey.Description})", null, (_, _) => ConfirmDiscard());
        }
        else
        {
            _menu.Items.Add("Teams meeting", null, (_, _) => _recorder.StartQuick());
            _menu.Items.Add("In person meeting", null, (_, _) => _recorder.StartInPerson());
            // "Other" is filled when the menu opens: the list of apps changes all day.
            var other = new ToolStripMenuItem("Other");
            var apps = ProcessCatalog.ListWindowedApps(_config.Blocklist);
            foreach (var app in apps)
            {
                var target = app;
                other.DropDownItems.Add(app.DisplayName, null, (_, _) => _recorder.StartApp(target));
            }
            if (apps.Count == 0) other.DropDownItems.Add(new ToolStripMenuItem("No app with a window") { Enabled = false });
            _menu.Items.Add(other);
        }
        // The pipeline has no language detector (W-08): the user declares the language.
        var language = new ToolStripMenuItem($"Language: {LanguageChoice.DisplayName(_recorder.Language)}");
        foreach (var code in _config.Languages)
        {
            var item = new ToolStripMenuItem(LanguageChoice.DisplayName(code)) { Checked = code == _recorder.Language };
            item.Click += (_, _) => _recorder.SetLanguage(code);
            language.DropDownItems.Add(item);
        }
        _menu.Items.Add(language);
        _menu.Items.Add(new ToolStripSeparator());
        // Read the registry every time: the user can change it in Settings > Apps > Startup.
        var login = new ToolStripMenuItem("Start at login") { Checked = LoginItem.IsEnabled() };
        login.Click += (_, _) => LoginItem.SetEnabled(!login.Checked);
        _menu.Items.Add(login);
        _menu.Items.Add("Open the transcripts folder", null, (_, _) => OpenTranscripts());
        _menu.Items.Add("Open the log", null, (_, _) => OpenFolder(_config.StateDir));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Quit Scribe", null, (_, _) => Quit());
    }

    private void ConfirmDiscard()
    {
        // Keep the job now: the recording can stop and be saved while the question is open.
        var job = _recorder.CurrentJobId;
        if (job is null) return;
        var answer = MessageBox.Show("Delete this recording? Nothing is saved.", "Scribe",
                                     MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (answer == DialogResult.Yes) _recorder.DiscardRecording(job);
    }

    private void UpdateState()
    {
        bool recording = _recorder.IsRecording;
        if (!recording && !_recorder.IsSaving && _quitWhenIdle)
        {
            _quitWhenIdle = false;
            ExitThread();
            return;
        }
        _icon.Icon = recording ? _recordingIcon : _idleIcon;
        // NotifyIcon.Text is limited to 127 characters.
        var language = LanguageChoice.DisplayName(_recorder.Language);
        string? pending = _recorder.IsCancelling ? "Stopping" : _recorder.IsStarting ? "Starting" : null;
        var text = recording ? $"Scribe: {pending ?? "RECORDING"} ({_recorder.ModeLabel}, {language})"
                             : _recorder.IsSaving ? "Scribe: saving" : $"Scribe: not recording ({language})";
        _icon.Text = text.Length > 127 ? text[..127] : text;
        if (recording) _indicator.ShowFrom(_recorder.Since!.Value, pending);
        else _indicator.Hide();
    }

    private void Notify(UserNotice notice)
    {
        Log.Info($"notice: {notice.Title}");
        _icon.ShowBalloonTip(5000, notice.Title, notice.Body, ToolTipIcon.None);
    }

    // SystemEvents can raise its events on its own thread. The recorder belongs to the UI thread.
    private void OnUi(Action action) => _ui.Send(_ => action(), null);

    private void OnSessionEnded(object? sender, SessionEndedEventArgs e)
    {
        // Sign-out or shutdown is now certain: keep the recording. SessionEnding is too early,
        // because another app can still cancel the shutdown, and the meeting goes on.
        // If Windows ends the process before the job is complete, recovery finishes it at the
        // next start: the audio is on disk.
        OnUi(() => _recorder.Stop(e.Reason == SessionEndReasons.Logoff ? "you signed out" : "Windows shut down"));
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) OnUi(_recorder.OnSuspend);
    }

    private void Quit()
    {
        if (_recorder.IsRecording)
        {
            var prompt = _recorder.IsStarting
                ? "Stop startup and quit? Scribe checks partial audio at the next start."
                : "A recording is in progress. Save it and quit?";
            var answer = MessageBox.Show(prompt, "Scribe",
                                         MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
            if (answer != DialogResult.OK) return;
        }
        _recorder.IsClosing = true;
        _quitWhenIdle = true;
        if (_recorder.IsRecording) _recorder.Stop("you quit Scribe");
        else UpdateState();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.SessionEnded -= OnSessionEnded;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _recoveryTimer.Dispose();
            _recorder.Dispose();
            _worker.Dispose();
            _hotkey.Dispose();
            _indicator.Dispose();
            _failedWatcher?.Dispose();
            _icon.Visible = false;
            _icon.Dispose();
            _menu.Dispose();
        }
        base.Dispose(disposing);
    }

    private void OpenTranscripts()
    {
        var path = _config.TranscriptDirectory;
        if (path is null)
            Notify(new("Cannot open transcripts", "Check the vault and transcript folder in config.toml."));
        else if (!Directory.Exists(path))
            Notify(new("No transcript folder yet", "Scribe creates it when it publishes the first transcript."));
        else
            OpenFolder(path);
    }

    private static void OpenFolder(string path)
    {
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true })?.Dispose();
    }

    /// <summary>
    /// Two icons that differ in shape and colour, not only in shade (hard invariant: the
    /// recording state must be unambiguous). Idle: a grey ring. Recording: a solid red disc.
    /// </summary>
    private static Icon DrawIcon(bool recording)
    {
        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            if (recording)
            {
                using var brush = new SolidBrush(Color.FromArgb(220, 20, 20));
                g.FillEllipse(brush, 2, 2, 28, 28);
                using var white = new SolidBrush(Color.White);
                g.FillEllipse(white, 11, 11, 10, 10);
            }
            else
            {
                using var pen = new Pen(Color.FromArgb(140, 140, 140), 4);
                g.DrawEllipse(pen, 4, 4, 24, 24);
            }
        }
        return Icon.FromHandle(bitmap.GetHicon());
    }
}
