using Scribe.Core;

namespace Scribe.Core.Tests;

public class PrivacyTests
{
    [Theory]
    [InlineData("inbox")]
    [InlineData("processing")]
    [InlineData("failed")]
    [InlineData("done")]
    [InlineData(".tmp")]
    [InlineData("archive")]
    public void Capture_and_setup_reject_a_vault_inside_private_data(string subdirectory)
    {
        using var sandbox = new Sandbox();
        var jobs = sandbox.Config.JobsRoot;
        var path = Path.Combine(sandbox.Root, "config", "config.toml");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"[paths]\njobs_root = '{jobs}'\nvault = '{Path.Combine(jobs, subdirectory, "notes")}'");
        Assert.Throws<InvalidDataException>(() => ScribeConfig.Load(path));
        Assert.Equal(InstallCheck.Result.Overlap,
            InstallCheck.Check(Path.Combine(sandbox.Root, "program"), "", path, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Paths_use_whole_components_and_ignore_case()
    {
        using var sandbox = new Sandbox();
        var config = sandbox.Config;
        Assert.True(config.OverlapsVault(sandbox.Root));
        Assert.True(config.OverlapsVault(config.StateDir.ToUpperInvariant()));
        Assert.False(config.OverlapsVault(config.StateDir + "-notes"));
        Assert.False(config.OverlapsVault(Path.Combine(config.JobsRoot, "notes")));
    }

    [Fact]
    public void A_linked_job_root_cannot_put_new_audio_in_the_vault()
    {
        using var sandbox = new Sandbox();
        var vault = Path.Combine(sandbox.Root, "vault");
        Directory.CreateDirectory(vault);
        try { Directory.CreateSymbolicLink(sandbox.Config.JobsRoot, vault); }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
        {
            // Some Windows accounts cannot make links. The manual junction check remains in CAPTURE.md.
            return;
        }
        Assert.True(sandbox.Config.OverlapsVault(vault));
    }

    [Fact]
    public void The_capture_log_rotates_by_size_and_expires_on_the_next_write()
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Root, "capture.log");
        File.WriteAllBytes(path, new byte[1_048_576]);
        var now = DateTime.UtcNow;
        Log.Append(path, "current", now);
        Assert.Equal("current", File.ReadAllText(path));
        Assert.Equal(1_048_576, new FileInfo(path + ".1").Length);
        Log.Append(path, "recent", now.AddDays(8));
        Assert.Equal("current", File.ReadAllText(path + ".1"));
        Log.Append(path, "fresh", now.AddDays(15));
        Assert.False(File.Exists(path + ".1"));
        Assert.Equal("fresh", File.ReadAllText(path));
    }

    [Fact]
    public void The_transcript_menu_uses_the_configured_vault_without_creating_folders()
    {
        using var sandbox = new Sandbox();
        var vault = Path.Combine(sandbox.Root, "team notes");
        var config = ScribeConfig.Parse($"[paths]\nvault = '{vault}'\nvault_transcripts_subdir = 'text/meeting notes'");
        Assert.Equal(Path.Combine(vault, "text", "meeting notes"), config.TranscriptDirectory);
        Assert.False(Directory.Exists(vault));
        Assert.Equal(Path.Combine(vault, "_scribe", "transcripts"),
            ScribeConfig.Parse($"[paths]\nvault = '{vault}'").TranscriptDirectory);
        Assert.Null((config with { VaultTranscriptsSubdir = "../audio" }).TranscriptDirectory);
        Assert.Null((config with { VaultTranscriptsSubdir = sandbox.Root }).TranscriptDirectory);
        Assert.Null(sandbox.Config.TranscriptDirectory);
    }
}
