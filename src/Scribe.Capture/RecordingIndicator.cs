using System.Drawing;
using System.Runtime.InteropServices;

namespace Scribe.Capture;

/// <summary>
/// A small "● REC 12:34" window, always on top, above the taskbar (decision W-03).
/// Windows hides notification-area icons in an overflow area by default, so the icon alone
/// does not meet the hard invariant: the user must always know the recording state without
/// thinking. This window cannot be hidden while a recording runs. It never takes the focus.
/// A right-click opens the same menu as the icon.
/// </summary>
internal sealed class RecordingIndicator : Form
{
    private const int WsExNoActivate = 0x0800_0000;
    private const int WsExToolWindow = 0x0000_0080;
    private const int WsExTopmost = 0x0000_0008;

    private readonly Label _label = new()
    {
        AutoSize = false,
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleCenter,
        ForeColor = Color.White,
        Font = new Font("Segoe UI", 10f, FontStyle.Bold),
    };
    private readonly System.Windows.Forms.Timer _clock = new() { Interval = 1000 };
    private long _sinceTicks;
    private string? _pending;

    public RecordingIndicator(ContextMenuStrip menu)
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(200, 16, 16);
        TopMost = true;
        // Size the box from the widest text at the current scaling, so that 175 % or 200 %
        // never cuts the time.
        var text = TextRenderer.MeasureText("● REC 000:00", _label.Font);
        var startup = TextRenderer.MeasureText("● REC Stopping", _label.Font);
        Size = new Size(Math.Max(text.Width, startup.Width) + 24, text.Height + 12);
        Controls.Add(_label);
        ContextMenuStrip = menu;
        _label.ContextMenuStrip = menu;
        _clock.Tick += (_, _) => Render();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= WsExNoActivate | WsExToolWindow | WsExTopmost;
            return parameters;
        }
    }

    public void ShowFrom(DateTimeOffset since, string? pending)
    {
        _pending = pending;
        // The clock counts on a monotonic timer: a wall clock that steps must not change it.
        // Set the base only when the box appears: StateChanged (a language change) calls this again.
        if (!Visible)
            _sinceTicks = Environment.TickCount64 - (long)Math.Max(0, (DateTimeOffset.UtcNow - since).TotalMilliseconds);
        Render();
        Show();
        if (pending is not null) Refresh();
        _clock.Start();
    }

    public new void Hide()
    {
        _clock.Stop();
        base.Hide();
    }

    private void Render()
    {
        var elapsed = TimeSpan.FromMilliseconds(Environment.TickCount64 - _sinceTicks);
        _label.Text = _pending is null ? $"● REC {(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}"
                                       : $"● REC {_pending}";
        // Every second, not only at start: a dock, an undock or a new primary screen during the
        // meeting must not leave the box outside the visible area, or under another topmost window.
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        var location = new Point(area.Right - Width - 12, area.Bottom - Height - 12);
        if (Location != location) Location = location;
        // Back on top, without the focus: the TopMost property gives no SWP_NOACTIVATE.
        if (IsHandleCreated)
            SetWindowPos(Handle, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoActivate = 0x0010;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _clock.Dispose();
            _label.Font.Dispose();
        }
        base.Dispose(disposing);
    }
}
