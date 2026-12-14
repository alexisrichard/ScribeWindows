using Scribe.Core;

namespace Scribe.Core.Tests;

public class CaptureStartupTests
{
    [Fact]
    public async Task A_slow_device_does_not_block_the_caller_and_cancellation_releases_both_streams()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<string>();
        var opening = CaptureStartup.OpenAsync(() => events.Add("mic"), () =>
        {
            events.Add("meeting");
            waiting.TrySetResult();
            cancel.Token.WaitHandle.WaitOne();
            cancel.Token.ThrowIfCancellationRequested();
        }, () => events.Add("release mic"), () => events.Add("release meeting"),
        cancel.Token, allowMicrophoneOnly: true);

        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(opening.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
        Assert.Equal(["mic", "meeting", "release mic", "release meeting"], events);
    }

    [Fact]
    public async Task A_cancelled_microphone_never_opens_the_meeting_stream()
    {
        using var cancel = new CancellationTokenSource();
        bool released = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CaptureStartup.OpenAsync(cancel.Cancel, () => Assert.Fail("Meeting opened"),
                () => released = true, () => Assert.Fail("Meeting release without start"),
                cancel.Token, allowMicrophoneOnly: true));
        Assert.True(released);
    }

    [Fact]
    public async Task Fallback_keeps_the_existing_microphone_and_releases_only_the_meeting_stream()
    {
        var events = new List<string>();
        await CaptureStartup.OpenAsync(() => events.Add("mic"), () => throw new TimeoutException(),
            () => events.Add("release mic"), () => events.Add("release meeting"),
            CancellationToken.None, allowMicrophoneOnly: true);
        Assert.Equal(["mic", "release meeting"], events);
    }

    [Fact]
    public async Task A_self_test_fails_instead_of_falling_back()
    {
        var events = new List<string>();
        await Assert.ThrowsAsync<TimeoutException>(() => CaptureStartup.OpenAsync(
            () => events.Add("mic"), () => throw new TimeoutException(),
            () => events.Add("release mic"), () => events.Add("release meeting"),
            CancellationToken.None, allowMicrophoneOnly: false));
        Assert.Equal(["mic", "release mic", "release meeting"], events);
    }

    [Fact]
    public async Task A_late_success_after_cancellation_cannot_become_a_recording()
    {
        using var cancel = new CancellationTokenSource();
        var events = new List<string>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CaptureStartup.OpenAsync(
            () => events.Add("mic"), cancel.Cancel, () => events.Add("release mic"),
            () => events.Add("release meeting"), cancel.Token, allowMicrophoneOnly: true));
        Assert.Equal(["mic", "release mic", "release meeting"], events);
    }

    [Fact]
    public void Cancellation_is_durable_before_the_devices_release_the_files()
    {
        using var sandbox = new Sandbox();
        var (folder, _) = JobWriter.MakeStaging(sandbox.Config, DateTimeOffset.UtcNow);
        var path = Path.Combine(folder, TrackFiles.Mic);
        File.WriteAllText(path, "synthetic");
        JobWriter.RequestDiscard(folder);
        Assert.True(JobWriter.DiscardRequested(folder));
        Assert.True(File.Exists(path));
        var results = Recovery.RecoverOrphans(sandbox.Config, DateTimeOffset.UtcNow, null);
        Assert.Contains(results, outcome => outcome.Action == "deleted");
        Assert.False(Directory.Exists(folder));
        Assert.Empty(Directory.GetDirectories(sandbox.Config.Inbox));
    }
}
