using Tomlyn;
using Tomlyn.Model;

namespace Scribe.Core;

/// <summary>
/// The capture app's view of config.toml. The pipeline reads the same file: one file holds
/// every path. The capture app reads only the keys below. A key that no component reads is a bug.
/// </summary>
public sealed record ScribeConfig
{
    public const string DefaultPath = "~/.config/scribe/config.toml";

    /// <summary>[paths].jobs_root — inbox/, processing/, done/, failed/ and .tmp/ live here.</summary>
    public required string JobsRoot { get; init; }

    /// <summary>[paths].state_dir — recording.json, logs, and the worker lock.</summary>
    public required string StateDir { get; init; }

    /// <summary>[transcribe].default_language — the capture side cannot know the language (language_source "default").</summary>
    public string DefaultLanguage { get; init; } = "fr";

    /// <summary>
    /// The keys of [transcribe.locales]: the languages that the pipeline accepts. The menu offers
    /// these, and only these. A job in another language fails in the pipeline.
    /// </summary>
    public IReadOnlyList<string> Languages { get; init; } = ["fr", "en"];

    /// <summary>[worker].min_duration_s — a shorter capture is a misfire. The app discards it.</summary>
    public double MinDurationS { get; init; } = 30;

    /// <summary>[tools].scribe — the pipeline command line (scribe.exe). The app starts "scribe worker".</summary>
    public string? ScribeCommand { get; init; }

    /// <summary>[capture].quick — process names that "Teams meeting" captures, in order of preference.</summary>
    public IReadOnlyList<string> Quick { get; init; } = ["ms-teams.exe", "Teams.exe"];

    /// <summary>[capture].blocklist — process names that the app never captures.</summary>
    public IReadOnlyList<string> Blocklist { get; init; } = [];

    /// <summary>[capture].heartbeat_s — how often recording.json is refreshed while recording.</summary>
    public double HeartbeatS { get; init; } = 30;

    // The installer checks these paths before it changes the program files.
    public string? Vault { get; init; }
    public string? Archive { get; init; }
    public string VaultTranscriptsSubdir { get; init; } = "_scribe/transcripts";

    /// <summary>Root of the year folders used by the publish stage. Never create it from the tray.</summary>
    public string? TranscriptDirectory
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Vault)) return null;
            var subdir = VaultTranscriptsSubdir;
            if (Path.IsPathRooted(subdir) || subdir.Split('/', '\\').Contains("..")) return null;
            var path = Path.GetFullPath(Path.Combine(Vault, subdir));
            var relative = Path.GetRelativePath(ResolveDirectory(Vault), ResolveDirectory(path));
            if (Path.IsPathRooted(relative) || relative == ".."
                || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
            return path;
        }
    }

    public double RecordingStateTtlS { get; init; } = 300;

    public string Inbox => Path.Combine(JobsRoot, "inbox");
    public string Failed => Path.Combine(JobsRoot, "failed");
    public string Tmp => Path.Combine(JobsRoot, ".tmp");
    public string RecordingState => Path.Combine(StateDir, "recording.json");
    public string CaptureLog => Path.Combine(StateDir, "capture.log");

    /// <summary>The path to load: $SCRIBE_CONFIG if set, else the default. The pipeline uses the same rule.</summary>
    public static string ResolvePath() =>
        ExpandHome(Environment.GetEnvironmentVariable("SCRIBE_CONFIG") is { Length: > 0 } env
            ? env : DefaultPath);

    public static ScribeConfig Load(string? path = null)
    {
        path ??= ResolvePath();
        if (!File.Exists(path))
            throw new FileNotFoundException(
                $"config not found at {path}. Run install.ps1, or set SCRIBE_CONFIG.", path);
        var config = Parse(File.ReadAllText(path), path);
        if (config.OverlapsVault(config.Vault))
            throw new InvalidDataException("Keep the vault separate from job, archive and state folders.");
        return config;
    }

    internal bool OverlapsVault(string? vault)
    {
        if (string.IsNullOrWhiteSpace(vault)) return false;
        string notes = ResolveDirectory(vault);
        string[] privatePaths = [Inbox, Failed, Tmp, Path.Combine(JobsRoot, "processing"),
                                 Path.Combine(JobsRoot, "done"), StateDir, Archive ?? Path.Combine(JobsRoot, "archive")];
        return privatePaths.Any(path => Overlap(notes, ResolveDirectory(path)));
    }

    internal static bool Overlap(string first, string second)
    {
        static bool Contains(string parent, string child)
        {
            var prefix = Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar;
            return child.Equals(parent, StringComparison.OrdinalIgnoreCase)
                || child.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        return Contains(first, second) || Contains(second, first);
    }

    // Resolve existing junctions even if the final recording directory does not exist yet.
    private static string ResolveDirectory(string path, int remainingLinks = 40)
    {
        if (remainingLinks == 0) throw new IOException("Too many links in a storage directory.");
        var full = Path.GetFullPath(path);
        string current = Path.GetPathRoot(full)!;
        foreach (var part in full[current.Length..].Split(Path.DirectorySeparatorChar,
                                                         StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            var directory = new DirectoryInfo(current);
            if (directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                var target = directory.ResolveLinkTarget(true)
                    ?? throw new IOException("Cannot resolve a linked storage directory.");
                // The target may itself use a linked parent. Normalize that prefix too.
                current = ResolveDirectory(target.FullName, remainingLinks - 1);
            }
        }
        return Path.TrimEndingDirectorySeparator(current);
    }

    public static ScribeConfig Parse(string text, string source = "<string>")
    {
        TomlTable root;
        try
        {
            root = Toml.ToModel(text, source);
        }
        catch (TomlException ex)
        {
            throw new InvalidDataException($"{source} is not valid TOML: {ex.Message}", ex);
        }

        var paths = Table(root, "paths");
        var transcribe = Table(root, "transcribe");
        var worker = Table(root, "worker");
        var tools = Table(root, "tools");
        var capture = Table(root, "capture");

        return new ScribeConfig
        {
            JobsRoot = ExpandHome(String(paths, "jobs_root") ?? "~/Scribe"),
            StateDir = ExpandHome(String(paths, "state_dir") ?? "~/.local/state/scribe"),
            Vault = String(paths, "vault") is { } vault ? ExpandHome(vault) : null,
            VaultTranscriptsSubdir = String(paths, "vault_transcripts_subdir") ?? "_scribe/transcripts",
            Archive = String(paths, "archive") is { } archive ? ExpandHome(archive) : null,
            RecordingStateTtlS = Number(worker, "recording_state_ttl_s") ?? 300,
            DefaultLanguage = String(transcribe, "default_language") ?? "fr",
            Languages = Table(transcribe ?? new TomlTable(), "locales")?.Keys.ToList() is { Count: > 0 } codes
                ? codes : ["fr", "en"],
            MinDurationS = Number(worker, "min_duration_s") ?? 30,
            ScribeCommand = String(tools, "scribe") is { } command ? ExpandHome(command) : null,
            Quick = Strings(capture, "quick") ?? ["ms-teams.exe", "Teams.exe"],
            Blocklist = Strings(capture, "blocklist") ?? [],
            HeartbeatS = Number(capture, "heartbeat_s") ?? 30,
        };
    }

    /// <summary>Expands a leading "~" to the user profile folder. The pipeline uses Path.expanduser, which does the same.</summary>
    public static string ExpandHome(string value)
    {
        if (value == "~") return Home();
        if (value.StartsWith("~/") || value.StartsWith("~\\"))
            return Path.GetFullPath(Path.Combine(Home(), value[2..]));
        return value;
    }

    private static string Home() => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static TomlTable? Table(TomlTable root, string name) =>
        root.TryGetValue(name, out var value) ? value as TomlTable : null;

    private static string? String(TomlTable? table, string key) =>
        table is not null && table.TryGetValue(key, out var value) ? value as string : null;

    private static double? Number(TomlTable? table, string key)
    {
        if (table is null || !table.TryGetValue(key, out var value)) return null;
        return value switch
        {
            long l => l,
            double d => d,
            _ => throw new InvalidDataException($"{key} must be a number, found {value}"),
        };
    }

    private static IReadOnlyList<string>? Strings(TomlTable? table, string key)
    {
        if (table is null || !table.TryGetValue(key, out var value)) return null;
        if (value is not TomlArray array || array.Any(item => item is not string))
            throw new InvalidDataException($"{key} must be a list of strings");
        return array.Cast<string>().ToList();
    }
}
