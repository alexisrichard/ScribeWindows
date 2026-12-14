using System.Security.Cryptography;

namespace Scribe.Core;

/// <summary>
/// File operations that the job contract depends on. On Windows a rename fails while another
/// process holds the file open (Defender, the search indexer, the worker reading
/// recording.json). That condition is temporary, so every rename here tries again for about
/// five seconds, then throws the last error. Never use a bare rename in this project.
/// </summary>
public static class FileOps
{
    /// <summary>
    /// Writes to a temporary file, flushes it to disk, then replaces the target in one step.
    /// A reader of the folder never sees a partial file.
    /// </summary>
    public static void AtomicWrite(string path, byte[] data) =>
        AtomicWrite(path, data, (from, to) => File.Move(from, to, overwrite: true), Thread.Sleep);

    internal static void AtomicWrite(string path, byte[] data, Action<string, string> replace,
                                     Action<TimeSpan> sleep)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, "." + Path.GetFileName(path) + ".tmp");
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(data);
            stream.Flush(flushToDisk: true);
        }
        Retry(() => replace(temp, path), sleep);
    }

    /// <summary>Renames a directory, with the retry policy of this class.</summary>
    public static void MoveDirectory(string from, string to) =>
        MoveDirectory(from, to, Directory.Move, Thread.Sleep);

    internal static void MoveDirectory(string from, string to, Action<string, string> move,
                                       Action<TimeSpan> sleep, int attempts = 10)
    {
        // A target that exists is a real conflict, not a lock: never retry it.
        if (Directory.Exists(to) || File.Exists(to))
            throw new IOException($"cannot move {from}: {to} exists");
        Retry(() => move(from, to), sleep, attempts);
    }

    internal static void Retry(Action action, Action<TimeSpan> sleep, int attempts = 10)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (attempt < attempts && IsTransient(ex))
            {
                sleep(TimeSpan.FromMilliseconds(100 * attempt));
            }
        }
    }

    // IOException covers a sharing violation. UnauthorizedAccessException is what
    // Directory.Move throws on Windows when a file inside the folder is open.
    // A missing source is not transient: it fails at once.
    private static bool IsTransient(Exception ex) =>
        ex is UnauthorizedAccessException
        || (ex is IOException && ex is not DirectoryNotFoundException && ex is not FileNotFoundException);

    /// <summary>
    /// Deletes a folder and checks that it is gone. Returns false if any part remains.
    /// Never throws: the caller decides what to tell the user.
    /// </summary>
    public static bool TryDeleteDirectory(string path, Action<TimeSpan>? sleep = null)
    {
        try
        {
            Retry(() =>
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }, sleep ?? Thread.Sleep);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"cannot delete: {ex.GetType().Name}");
        }
        return !Directory.Exists(path);
    }

    public static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}
