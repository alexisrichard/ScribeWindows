using System.Globalization;
using Scribe.Core;

namespace Scribe.Capture;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // The package runs this check with the same TOML parser as the capture app.
        if (args.Length > 0 && args[0] == "--check-install")
        {
            try
            {
                if (args.Length is not (2 or 3)) return (int)InstallCheck.Result.Unknown;
                return (int)InstallCheck.Check(args[1], args.Length == 3 ? args[2] : "",
                                               ScribeConfig.ResolvePath(), DateTimeOffset.UtcNow);
            }
            catch (Exception)
            {
                return (int)InstallCheck.Result.Unknown;
            }
        }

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
        Application.ThreadException += (_, e) => Log.Error($"unhandled exception on the UI thread: {e.Exception.GetType().Name}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error($"fatal exception: {e.ExceptionObject.GetType().Name}");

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
            MessageBox.Show("Scribe or its installer is already running.", "Scribe");
            return 0;
        }

        Log.Info($"Scribe {typeof(Program).Assembly.GetName().Version} started");
        Application.Run(new TrayApp(config));
        Log.Info("Scribe stopped");
        return 0;
    }
}
