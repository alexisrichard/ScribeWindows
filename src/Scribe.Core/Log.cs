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
                if (_path is not null) File.AppendAllText(_path, line);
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
}
