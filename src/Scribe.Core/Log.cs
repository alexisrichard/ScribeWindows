namespace Scribe.Core;

/// <summary>Appends lines to capture.log in the state folder. A log failure never stops a recording.</summary>
public static class Log
{
    private static readonly Lock Gate = new();
    private static string? _path;

    public static void Configure(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _path = path;
    }

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message) => Write("ERROR", message);

    private static void Write(string level, string message)
    {
        var line = $"{Time.Iso8601(DateTimeOffset.UtcNow)} {level} {message}{Environment.NewLine}";
        lock (Gate)
        {
            try
            {
                if (_path is not null) Append(_path, line, DateTime.UtcNow);
            }
            catch (IOException)
            {
                // The log is a diagnostic aid. Losing a line is better than losing the meeting.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    internal static void Append(string path, string line, DateTime now)
    {
        var current = new FileInfo(path);
        var previous = new FileInfo(path + ".1");
        if (previous.Exists && previous.CreationTimeUtc <= now.AddDays(-14)) previous.Delete();
        if (current.Exists)
        {
            if (current.CreationTimeUtc <= now.AddDays(-14)) current.Delete();
            else if (current.Length >= 1_048_576 || current.CreationTimeUtc <= now.AddDays(-7))
                // Keep log retries short. A file viewer must not stall capture.
                FileOps.Retry(() => File.Move(path, previous.FullName, overwrite: true),
                              _ => Thread.Yield(), attempts: 2);
        }
        File.AppendAllText(path, line);
    }
}
