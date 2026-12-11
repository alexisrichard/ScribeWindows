using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Scribe.Capture;

/// <summary>
/// A process tree that the app can capture: the root process and a name for the menu.
/// DisplayName can hold a window title (an email subject, a document name): it is for the menu
/// only. The log and meta.json get AppName.
/// </summary>
internal sealed record CaptureTarget(int ProcessId, string ProcessName, string DisplayName)
{
    public string AppName => Path.GetFileNameWithoutExtension(ProcessName);
}

/// <summary>
/// Finds the process to capture. Process loopback captures a process and its descendants, so the
/// app always takes the ROOT of an app's tree: the first process of that name whose parent has
/// another name. A child process would miss the audio of its siblings.
/// </summary>
internal static class ProcessCatalog
{
    /// <summary>The first app of the quick list that runs, after the blocklist.</summary>
    public static CaptureTarget? FindQuick(IReadOnlyList<string> quick, IReadOnlyList<string> blocklist)
    {
        var snapshot = Snapshot();
        foreach (var name in quick)
        {
            if (IsBlocked(name, blocklist)) continue;
            var root = FindRoot(snapshot, name);
            if (root is not null) return root;
        }
        return null;
    }

    /// <summary>Apps with a visible window, one entry per executable, for "Other ▸".</summary>
    public static List<CaptureTarget> ListWindowedApps(IReadOnlyList<string> blocklist)
    {
        var snapshot = Snapshot();
        int self = Environment.ProcessId;
        var names = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id == self || process.MainWindowHandle == IntPtr.Zero
                        || string.IsNullOrWhiteSpace(process.MainWindowTitle)) continue;
                    var exe = process.ProcessName + ".exe";
                    if (IsBlocked(exe, blocklist) || exe.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase))
                        continue;
                    names.TryAdd(exe, process.MainWindowTitle);
                }
                catch (InvalidOperationException) { } // the process ended
                catch (System.ComponentModel.Win32Exception) { } // no access
            }
        }
        var targets = new List<CaptureTarget>();
        foreach (var (exe, title) in names)
        {
            var root = FindRoot(snapshot, exe);
            if (root is not null) targets.Add(root with { DisplayName = $"{Path.GetFileNameWithoutExtension(exe)} — {Shorten(title)}" });
        }
        return targets;
    }

    public static bool IsBlocked(string exe, IReadOnlyList<string> blocklist) =>
        blocklist.Any(b => b.Equals(exe, StringComparison.OrdinalIgnoreCase));

    private static string Shorten(string title) => title.Length <= 40 ? title : title[..39] + "…";

    private sealed record Entry(int Pid, int ParentPid, string Exe);

    private static CaptureTarget? FindRoot(IReadOnlyList<Entry> snapshot, string exe)
    {
        var byPid = snapshot.GroupBy(e => e.Pid).ToDictionary(g => g.Key, g => g.First());
        var roots = snapshot
            .Where(e => e.Exe.Equals(exe, StringComparison.OrdinalIgnoreCase))
            .Where(e => !byPid.TryGetValue(e.ParentPid, out var parent)
                        || !parent.Exe.Equals(exe, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (roots.Count == 0) return null;
        // Several trees of the same app: take the oldest, which is normally the main instance.
        var chosen = roots.OrderBy(e => StartTime(e.Pid)).First();
        return new CaptureTarget(chosen.Pid, chosen.Exe, Path.GetFileNameWithoutExtension(chosen.Exe));
    }

    private static DateTime StartTime(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.StartTime;
        }
        catch (Exception)
        {
            return DateTime.MaxValue;
        }
    }

    private static List<Entry> Snapshot()
    {
        var entries = new List<Entry>();
        IntPtr handle = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (handle == InvalidHandle) return entries;
        try
        {
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
            for (bool ok = Process32FirstW(handle, ref entry); ok; ok = Process32NextW(handle, ref entry))
                entries.Add(new Entry((int)entry.ProcessId, (int)entry.ParentProcessId, entry.ExeFile));
        }
        finally
        {
            CloseHandle(handle);
        }
        return entries;
    }

    private const uint SnapProcess = 0x2;
    private static readonly IntPtr InvalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
