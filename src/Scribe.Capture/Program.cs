using System.Globalization;
using Scribe.Core;

namespace Scribe.Capture;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        ScribeConfig config;
        try
        {
            config = ScribeConfig.Load();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Scribe cannot start", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        Log.Configure(config.CaptureLog);
        // An exception in a menu handler or a timer must not end the app with a recording open,
        // and must not hide behind a dialog that nobody reads. Log it and keep running.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Error($"unhandled exception on the UI thread: {e.Exception}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error($"fatal exception: {e.ExceptionObject}");

        if (args.Length >= 1 && args[0] == "--self-test")
        {
            var mode = args.Length >= 2 ? args[1] : "in-person";
            int seconds = args.Length >= 3 && int.TryParse(args[2], NumberStyles.Integer,
                                                            CultureInfo.InvariantCulture, out var s) ? s : 10;
            if (mode is not ("teams" or "in-person"))
            {
                MessageBox.Show("Usage: ScribeCapture.exe --self-test teams|in-person [seconds]", "Scribe");
                return 2;
            }
            return SelfTest.Run(config, mode, Math.Clamp(seconds, 3, 600));
        }

        // One instance per user session: two apps would write the same recording.json.
        using var single = new Mutex(initiallyOwned: true, @"Local\Scribe.Capture", out bool first);
        if (!first)
        {
            MessageBox.Show("Scribe is already running. Look for its icon in the notification area.", "Scribe");
            return 0;
        }

        Log.Info($"Scribe {typeof(Program).Assembly.GetName().Version} started, config {ScribeConfig.ResolvePath()}");
        Application.Run(new TrayApp(config));
        Log.Info("Scribe stopped");
        return 0;
    }
}
