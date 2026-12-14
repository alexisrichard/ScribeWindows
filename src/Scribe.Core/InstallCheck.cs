using System.Text.Json;

namespace Scribe.Core;

/// <summary>The installer holds the same session mutex as the capture app during this check.</summary>
public static class InstallCheck
{
    public enum Result { Ready = 0, Overlap = 10, Recording = 11, Unknown = 12 }

    public static Result Check(string installDir, string vault, string configPath, DateTimeOffset now)
    {
        ScribeConfig config;
        try
        {
            config = ScribeConfig.Parse(File.ReadAllText(configPath), configPath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            config = ScribeConfig.Parse("");
        }

        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDir));
        if (Path.GetPathRoot(root) == root) return Result.Overlap;
        var data = new[] { config.JobsRoot, config.StateDir, config.Archive, config.Vault, vault,
                           Path.GetDirectoryName(Path.GetFullPath(configPath)) };
        foreach (var item in data)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            if (!Path.IsPathFullyQualified(item)) return Result.Unknown;
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(item));
            if (ScribeConfig.Overlap(root, path)) return Result.Overlap;
        }

        if (config.OverlapsVault(config.Vault) || config.OverlapsVault(vault)) return Result.Overlap;

        try
        {
            using var state = JsonDocument.Parse(File.ReadAllText(config.RecordingState));
            var json = state.RootElement;
            if (!json.GetProperty("recording").GetBoolean()) return Result.Ready;
            var updated = json.GetProperty("updated_at").GetDateTimeOffset();
            if (!(config.RecordingStateTtlS > 0) || !double.IsFinite(config.RecordingStateTtlS))
                return Result.Unknown;
            return (now - updated).TotalSeconds <= config.RecordingStateTtlS ? Result.Recording : Result.Ready;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Result.Ready;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                      or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return Result.Unknown;
        }
    }
}
