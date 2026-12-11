using System.Runtime.InteropServices;
using Scribe.Core;

namespace Scribe.Capture;

/// <summary>
/// The global stop-and-discard shortcut: it stops at once and deletes the recording, with no job.
/// Ctrl+Alt+Shift+D is the Windows form of the macOS ⌃⌥⌘D.
/// </summary>
internal sealed class PanicHotkey : NativeWindow, IDisposable
{
    public const string Description = "Ctrl+Alt+Shift+D";

    private const int WmHotkey = 0x0312;
    private const uint ModAlt = 0x1, ModControl = 0x2, ModShift = 0x4, ModNoRepeat = 0x4000;
    private const int Id = 0x5C1B;

    private readonly Action _onPressed;

    public PanicHotkey(Action onPressed)
    {
        _onPressed = onPressed;
        CreateHandle(new CreateParams());
        Registered = RegisterHotKey(Handle, Id, ModControl | ModAlt | ModShift | ModNoRepeat, (uint)Keys.D);
        if (!Registered) Log.Warn($"{Description} is taken by another app: no panic shortcut");
    }

    public bool Registered { get; }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmHotkey && m.WParam == Id) _onPressed();
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (Registered) UnregisterHotKey(Handle, Id);
        DestroyHandle();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint key);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
