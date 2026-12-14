using Scribe.Core;

namespace Scribe.Core.Tests;

public class InstallCheckTests
{
    [Fact]
    public void A_first_install_checks_the_selected_vault_before_writing_anything()
    {
        using var sandbox = new Sandbox();
        var config = Path.Combine(sandbox.Root, "config", "config.toml");
        var program = Path.Combine(sandbox.Root, "program");
        Assert.Equal(InstallCheck.Result.Overlap,
            InstallCheck.Check(program, Path.Combine(program, "notes"), config, DateTimeOffset.UtcNow));
        Assert.False(Directory.Exists(program));
    }

    [Fact]
    public void The_effective_state_directory_and_ttl_control_an_update()
    {
        using var sandbox = new Sandbox();
        var now = DateTimeOffset.UtcNow;
        var path = Path.Combine(sandbox.Root, "config", "config.toml");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"""
            [paths]
            state_dir = '{sandbox.Config.StateDir}'
            [worker]
            recording_state_ttl_s = 900
            """);
        InstallCheck.Result Check() =>
            InstallCheck.Check(Path.Combine(sandbox.Root, "program"), "", path, now);
        Assert.Equal(InstallCheck.Result.Ready, Check());
        RecordingState.Write(sandbox.Config.RecordingState, true, "test", now.AddMinutes(-8));
        Assert.Equal(InstallCheck.Result.Recording, Check());
        RecordingState.Write(sandbox.Config.RecordingState, true, "test", now.AddMinutes(-16));
        Assert.Equal(InstallCheck.Result.Ready, Check());
        File.WriteAllText(sandbox.Config.RecordingState, "{");
        Assert.Equal(InstallCheck.Result.Unknown, Check());
        RecordingState.Write(sandbox.Config.RecordingState, false, null, now);
        Assert.Equal(InstallCheck.Result.Ready, Check());
    }

    [Theory]
    [InlineData("vault")]
    [InlineData("archive")]
    [InlineData("jobs_root")]
    [InlineData("state_dir")]
    public void Setup_rejects_an_overlap_in_either_direction(string key)
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Root, "config", "config.toml");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var data = Path.Combine(sandbox.Root, "parent", "data");
        File.WriteAllText(path, $"[paths]\n{key} = '{data}'");
        InstallCheck.Result Check(string install, string vault = "") =>
            InstallCheck.Check(install, vault, path, DateTimeOffset.UtcNow);
        Assert.Equal(InstallCheck.Result.Overlap, Check(data));
        Assert.Equal(InstallCheck.Result.Overlap, Check(Path.GetDirectoryName(data)!));
        Assert.Equal(InstallCheck.Result.Overlap, Check(Path.Combine(data, "app")));
        Assert.Equal(InstallCheck.Result.Ready, Check(data + "-program"));
        Assert.Equal(InstallCheck.Result.Overlap, Check(data + "-program", Path.Combine(data + "-program", "notes")));
    }
}
