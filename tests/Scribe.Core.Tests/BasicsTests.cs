using System.Text.Json;
using System.Text.RegularExpressions;
using Scribe.Core;

namespace Scribe.Core.Tests;

public class TimeTests
{
    [Fact]
    public void Iso8601_is_utc_with_z()
    {
        var value = new DateTimeOffset(2026, 8, 14, 11, 30, 12, TimeSpan.FromHours(2));
        Assert.Equal("2026-08-14T09:30:12Z", Time.Iso8601(value));
    }

    [Theory]
    [InlineData(10_000_000L, 10_000_000L, 10_000_000L)]   // 1 s at 10 MHz
    [InlineData(3_000_000L, 3_000_000L, 10_000_000L)]     // 1 s at 3 MHz
    [InlineData(1_500_000L, 3_000_000L, 5_000_000L)]      // 0.5 s
    public void CounterToHns_converts(long ticks, long frequency, long expected) =>
        Assert.Equal(expected, Time.CounterToHns(ticks, frequency));

    [Fact]
    public void CounterToHns_does_not_overflow_after_a_long_uptime()
    {
        // 300 days at 10 MHz: ticks × 10^7 would overflow a long.
        long frequency = 10_000_000;
        long ticks = 300L * 86_400 * frequency + 7;
        Assert.Equal(ticks, Time.CounterToHns(ticks, frequency));
    }
}

public class JobIdTests
{
    // The pattern of the pipeline schema (job-meta.schema.json).
    private static readonly Regex Pattern = new(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{6}Z-[a-z0-9]{6}$");

    [Fact]
    public void Make_matches_the_schema_pattern_and_parses_back()
    {
        var start = new DateTimeOffset(2026, 8, 14, 9, 30, 12, TimeSpan.Zero);
        var id = JobId.Make(start);
        Assert.Matches(Pattern, id);
        Assert.StartsWith("2026-08-14T093012Z-", id);
        Assert.Equal(start, JobId.TryParseStart(id));
    }

    [Fact]
    public void Two_ids_in_the_same_second_differ()
    {
        var start = DateTimeOffset.UtcNow;
        var ids = Enumerable.Range(0, 50).Select(_ => JobId.Make(start)).ToHashSet();
        Assert.Equal(50, ids.Count);
    }

    [Fact]
    public void TryParseStart_rejects_other_names() =>
        Assert.Null(JobId.TryParseStart("not-a-job"));
}

public class FileOpsTests
{
    [Fact]
    public void AtomicWrite_replaces_an_existing_file_and_leaves_no_temp_file()
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Root, "a.json");
        File.WriteAllText(path, "old");
        FileOps.AtomicWrite(path, "new"u8.ToArray());
        Assert.Equal("new", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(sandbox.Root));
    }

    [Fact]
    public void AtomicWrite_retries_while_a_reader_holds_the_target()
    {
        // On Windows the worker reading recording.json makes the replace fail for a moment.
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Root, "recording.json");
        int calls = 0;
        FileOps.AtomicWrite(path, "x"u8.ToArray(), (from, to) =>
        {
            if (++calls < 3) throw new UnauthorizedAccessException("in use");
            File.Move(from, to, overwrite: true);
        }, _ => { });
        Assert.Equal(3, calls);
        Assert.Equal("x", File.ReadAllText(path));
    }

    [Fact]
    public void MoveDirectory_retries_a_transient_lock_then_succeeds()
    {
        int calls = 0;
        var sleeps = new List<TimeSpan>();
        FileOps.MoveDirectory("from", "to-" + Guid.NewGuid(), (_, _) =>
        {
            if (++calls < 3) throw new UnauthorizedAccessException("file in use");
        }, sleeps.Add);
        Assert.Equal(3, calls);
        Assert.Equal(2, sleeps.Count);
    }

    [Fact]
    public void MoveDirectory_gives_up_after_the_last_attempt()
    {
        int calls = 0;
        Assert.Throws<IOException>(() => FileOps.MoveDirectory("from", "to-" + Guid.NewGuid(),
            (_, _) => { calls++; throw new IOException("sharing violation"); }, _ => { }, attempts: 4));
        Assert.Equal(4, calls);
    }

    [Fact]
    public void MoveDirectory_does_not_retry_a_missing_source()
    {
        int calls = 0;
        Assert.Throws<DirectoryNotFoundException>(() => FileOps.MoveDirectory("from", "to-" + Guid.NewGuid(),
            (_, _) => { calls++; throw new DirectoryNotFoundException(); }, _ => { }));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void MoveDirectory_refuses_a_target_that_exists()
    {
        using var sandbox = new Sandbox();
        var from = Directory.CreateDirectory(Path.Combine(sandbox.Root, "a")).FullName;
        var to = Directory.CreateDirectory(Path.Combine(sandbox.Root, "b")).FullName;
        Assert.Throws<IOException>(() => FileOps.MoveDirectory(from, to));
        Assert.True(Directory.Exists(from));
    }
}

public class RecordingStateTests
{
    [Fact]
    public void Write_follows_the_worker_contract()
    {
        using var sandbox = new Sandbox();
        var path = sandbox.Config.RecordingState;
        var now = new DateTimeOffset(2026, 8, 14, 9, 30, 12, TimeSpan.Zero);
        RecordingState.Write(path, true, "2026-08-14T093012Z-a1b2c3", now);
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        Assert.True(doc.RootElement.GetProperty("recording").GetBoolean());
        Assert.Equal("2026-08-14T093012Z-a1b2c3", doc.RootElement.GetProperty("job_id").GetString());
        Assert.Equal("2026-08-14T09:30:12Z", doc.RootElement.GetProperty("updated_at").GetString());

        RecordingState.Write(path, false, null, now);
        using var stopped = JsonDocument.Parse(File.ReadAllText(path));
        Assert.False(stopped.RootElement.GetProperty("recording").GetBoolean());
        Assert.False(stopped.RootElement.TryGetProperty("job_id", out _));
    }
}

public class ConfigTests
{
    [Fact]
    public void Parse_reads_the_capture_keys()
    {
        var config = ScribeConfig.Parse("""
            [paths]
            jobs_root = "C:/Data/Scribe"
            state_dir = "C:/Data/state"
            [transcribe]
            default_language = "en"
            [worker]
            min_duration_s = 45
            [tools]
            scribe = "C:/Apps/Scribe/venv/Scripts/scribe.exe"
            [capture]
            quick = ["ms-teams.exe"]
            blocklist = ["spotify.exe"]
            heartbeat_s = 15
            """);
        Assert.Equal("C:/Data/Scribe", config.JobsRoot);
        Assert.Equal("en", config.DefaultLanguage);
        Assert.Equal(45, config.MinDurationS);
        Assert.Equal("C:/Apps/Scribe/venv/Scripts/scribe.exe", config.ScribeCommand);
        Assert.Equal(["ms-teams.exe"], config.Quick);
        Assert.Equal(["spotify.exe"], config.Blocklist);
        Assert.Equal(15, config.HeartbeatS);
    }

    [Fact]
    public void Parse_uses_defaults_and_expands_home()
    {
        var config = ScribeConfig.Parse("");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(Path.GetFullPath(Path.Combine(home, "Scribe")), config.JobsRoot);
        Assert.Equal("fr", config.DefaultLanguage);
        Assert.Contains("ms-teams.exe", config.Quick);
        Assert.Null(config.ScribeCommand);
    }

    [Fact]
    public void The_installer_template_gives_the_keys_that_the_app_reads()
    {
        // The same file that install.ps1 fills and that the pipeline tests read.
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "config.template.toml"))
            .Replace("{{VAULT}}", "C:/Vault").Replace("{{INSTALL}}", "C:/Scribe")
            .Replace("{{WHISPER_MODEL}}", "ggml-tiny.bin").Replace("{{THREADS}}", "4")
            .Replace("{{LANGUAGE}}", "en");
        Assert.DoesNotContain("{{", text);
        var config = ScribeConfig.Parse(text);
        Assert.Equal("C:/Scribe/venv/Scripts/scribe.exe", config.ScribeCommand);
        Assert.Equal(["ms-teams.exe", "Teams.exe"], config.Quick);
        Assert.Equal(30, config.HeartbeatS);
        Assert.Equal(["fr", "en"], config.Languages);
        Assert.Contains(config.DefaultLanguage, config.Languages);
        Assert.Equal("en", config.DefaultLanguage);   // install.ps1 -Language reaches the app
    }

    [Fact]
    public void Parse_rejects_a_wrong_type() =>
        Assert.Throws<InvalidDataException>(() => ScribeConfig.Parse("[capture]\nquick = \"ms-teams.exe\""));

    [Fact]
    public void Parse_rejects_invalid_toml() =>
        Assert.Throws<InvalidDataException>(() => ScribeConfig.Parse("[paths\n"));
}
