using System.Text.Json;
using Json.Schema;
using Scribe.Core;

namespace Scribe.Core.Tests;

public class JobWriterTests
{
    private static readonly DateTimeOffset Start = new(2026, 8, 14, 9, 30, 12, TimeSpan.Zero);

    /// <summary>The pipeline's own schema. The test fails if the two sides of the contract disagree.</summary>
    private static readonly JsonSchema Schema = JsonSchema.FromText(File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "job-meta.schema.json")));

    private static (string Staging, string JobId, CaptureResult Result) Capture(
        Sandbox sandbox, params string[] roles)
    {
        var (staging, jobId) = JobWriter.MakeStaging(sandbox.Config, Start);
        var tracks = new List<TrackResult>();
        foreach (var role in roles)
        {
            var file = role == Roles.Sys ? TrackFiles.Sys : role == Roles.Single ? TrackFiles.Single : TrackFiles.Mic;
            var path = Path.Combine(staging, file);
            Sandbox.WriteTone(path, 4800);
            tracks.Add(new TrackResult(path, role, 48_000, 1, 0.25f, 10));
        }
        return (staging, jobId, new CaptureResult(tracks, Start, Start.AddMinutes(5), null));
    }

    private static JsonElement ReadMeta(string jobFolder) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(jobFolder, "meta.json"))).RootElement;

    private static void AssertValid(string jobFolder)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(jobFolder, "meta.json")));
        var result = Schema.Evaluate(doc.RootElement, new EvaluationOptions { OutputFormat = OutputFormat.List });
        Assert.True(result.IsValid, string.Join("; ", result.Details
            .Where(d => d.Errors is not null).SelectMany(d => d.Errors!.Values)));
    }

    [Fact]
    public void A_dual_capture_lands_in_inbox_with_a_valid_meta()
    {
        using var sandbox = new Sandbox();
        var (staging, jobId, result) = Capture(sandbox, Roles.Mic, Roles.Sys);
        var folder = JobWriter.Finalize(sandbox.Config, staging, jobId, result, "ms-teams.exe",
                                        "Microsoft Teams", [], JobLanguage.Declared("en"));

        Assert.Equal(Path.Combine(sandbox.Config.Inbox, jobId), folder);
        Assert.False(Directory.Exists(staging));
        AssertValid(folder);
        var meta = ReadMeta(folder);
        Assert.Equal("windows", meta.GetProperty("source").GetString());
        Assert.Equal(1, meta.GetProperty("schema_version").GetInt32());
        Assert.Equal("en", meta.GetProperty("language").GetString());
        Assert.Equal("user", meta.GetProperty("language_source").GetString());
        Assert.Equal("exact", meta.GetProperty("time_source").GetString());
        Assert.Equal("ms-teams.exe", meta.GetProperty("process_name").GetString());
        var roles = meta.GetProperty("tracks").EnumerateArray().Select(t => t.GetProperty("role").GetString());
        Assert.Equal(["mic", "sys"], roles);
        var micTrack = meta.GetProperty("tracks")[0];
        Assert.Equal(FileOps.Sha256(Path.Combine(folder, "mic.wav")), micTrack.GetProperty("sha256").GetString());
    }

    [Fact]
    public void A_lone_mic_track_becomes_single()
    {
        // A crash between the creation of mic.wav and sys.wav. A lone "mic" track would never be
        // diarized, and the pipeline would label every voice in the room "Me".
        using var sandbox = new Sandbox();
        var (staging, jobId, result) = Capture(sandbox, Roles.Mic, Roles.Sys);
        File.Delete(Path.Combine(staging, TrackFiles.Sys));
        var folder = JobWriter.Finalize(sandbox.Config, staging, jobId, result, null, null, [],
                                        JobLanguage.Declared("fr"));

        var track = Assert.Single(ReadMeta(folder).GetProperty("tracks").EnumerateArray());
        Assert.Equal("single", track.GetProperty("role").GetString());
        Assert.Equal("audio.wav", track.GetProperty("file").GetString());
        Assert.True(File.Exists(Path.Combine(folder, "audio.wav")));
        Assert.False(File.Exists(Path.Combine(folder, "mic.wav")));
        AssertValid(folder);
    }

    [Fact]
    public void Notes_are_joined_into_meta()
    {
        using var sandbox = new Sandbox();
        var (staging, jobId, result) = Capture(sandbox, Roles.Single);
        var folder = JobWriter.Finalize(sandbox.Config, staging, jobId, result, null, null, ["a", "b"],
                                        JobLanguage.Declared("fr"));
        Assert.Equal("a; b", ReadMeta(folder).GetProperty("notes").GetString());
        AssertValid(folder);
    }

    [Fact]
    public void Discard_leaves_no_residue()
    {
        using var sandbox = new Sandbox();
        var (staging, _, _) = Capture(sandbox, Roles.Single);
        JobWriter.Discard(staging);
        Assert.False(Directory.Exists(staging));
        Assert.Empty(Directory.GetDirectories(sandbox.Config.Inbox));
    }
}

public class LanguageChoiceTests
{
    [Fact]
    public void The_choice_survives_a_restart()
    {
        using var sandbox = new Sandbox();
        Assert.Equal("fr", LanguageChoice.Load(sandbox.Config));
        LanguageChoice.Save(sandbox.Config, "en");
        Assert.Equal("en", LanguageChoice.Load(sandbox.Config));
    }

    [Fact]
    public void A_language_that_the_pipeline_does_not_know_falls_back_to_the_default()
    {
        using var sandbox = new Sandbox();
        Directory.CreateDirectory(sandbox.Config.StateDir);
        File.WriteAllText(Path.Combine(sandbox.Config.StateDir, LanguageChoice.FileName), "de\n");
        Assert.Equal("fr", LanguageChoice.Load(sandbox.Config));
        Assert.Throws<ArgumentException>(() => LanguageChoice.Save(sandbox.Config, "de"));
    }
}

public class CaptureReviewTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;

    private static CaptureResult Result(params TrackResult[] tracks) =>
        new(tracks, Start, Start.AddMinutes(10), null);

    [Fact]
    public void A_healthy_capture_gives_no_note()
    {
        var (notes, notices) = CaptureReview.Review(Result(
            new TrackResult("m", Roles.Mic, 48_000, 1, 0.3f, 100), new TrackResult("s", Roles.Sys, 48_000, 1, 0.4f, 90)), null);
        Assert.Empty(notes);
        Assert.Empty(notices);
    }

    [Fact]
    public void A_sys_track_with_no_packet_is_reported()
    {
        var (notes, notices) = CaptureReview.Review(Result(
            new TrackResult("m", Roles.Mic, 48_000, 1, 0.3f, 100), new TrackResult("s", Roles.Sys, 48_000, 1, 0f, 0)), null);
        Assert.Contains(notes, n => n.Contains("no audio packets"));
        Assert.Single(notices);
    }

    [Fact]
    public void A_silent_microphone_is_reported()
    {
        var (notes, _) = CaptureReview.Review(Result(new TrackResult("m", Roles.Single, 48_000, 1, 0f, 100)), null);
        Assert.Contains(notes, n => n.StartsWith("single track is digitally silent"));
    }

    [Fact]
    public void Overload_is_reported_with_its_peak()
    {
        var (notes, notices) = CaptureReview.Review(Result(new TrackResult("m", Roles.Mic, 48_000, 1, 2.5f, 100),
                                                           new TrackResult("s", Roles.Sys, 48_000, 1, 0.5f, 100)), null);
        Assert.Contains(notes, n => n.StartsWith("mic track overloaded: peak 2.50 (8.0 dB"));
        Assert.Contains(notices, n => n.Title == "Recording was too loud");
    }

    [Fact]
    public void A_recovered_job_has_no_level_notes()
    {
        var (notes, notices) = CaptureReview.Review(Result(new TrackResult("m", Roles.Mic, 48_000, 1, 0f, -1),
                                                           new TrackResult("s", Roles.Sys, 48_000, 1, 0f, -1)), "startup");
        Assert.Equal(["startup"], notes);
        Assert.Empty(notices);
    }
}

public class RecoveryTests
{
    private static DateTimeOffset Age(string path, TimeSpan age)
    {
        var when = DateTimeOffset.UtcNow - age;
        File.SetLastWriteTimeUtc(path, when.UtcDateTime);
        return when;
    }

    private static string Orphan(Sandbox sandbox, TimeSpan length, params string[] files)
    {
        var start = DateTimeOffset.UtcNow - length - TimeSpan.FromMinutes(5);
        var (staging, _) = JobWriter.MakeStaging(sandbox.Config, start);
        foreach (var file in files)
        {
            var path = Path.Combine(staging, file);
            // The real length: recovery decides the minimum length from the audio.
            Sandbox.WriteTone(path, (int)(length.TotalSeconds * 48_000));
            Age(path, TimeSpan.FromMinutes(5));
        }
        return staging;
    }

    [Fact]
    public void A_crashed_dual_capture_is_finalized_with_derived_times()
    {
        using var sandbox = new Sandbox();
        var staging = Orphan(sandbox, TimeSpan.FromSeconds(31), TrackFiles.Mic, TrackFiles.Sys);
        var outcome = Assert.Single(Recovery.RecoverOrphans(sandbox.Config, DateTimeOffset.UtcNow));
        Assert.Equal("recovered", outcome.Action);
        var folder = Path.Combine(sandbox.Config.Inbox, Path.GetFileName(staging));
        using var meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "meta.json")));
        Assert.Equal("derived-from-mtime", meta.RootElement.GetProperty("time_source").GetString());
        // Nobody declared the language of a recovered job: the pipeline must mark it uncertain.
        Assert.Equal("default", meta.RootElement.GetProperty("language_source").GetString());
        Assert.Equal(2, meta.RootElement.GetProperty("tracks").GetArrayLength());
    }

    [Fact]
    public void A_finished_job_whose_move_failed_is_moved_with_its_meta_unchanged()
    {
        using var sandbox = new Sandbox();
        var started = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(20);
        var (staging, jobId) = JobWriter.MakeStaging(sandbox.Config, started);
        var mic = Path.Combine(staging, TrackFiles.Mic);
        var sys = Path.Combine(staging, TrackFiles.Sys);
        Sandbox.WriteTone(mic, 4800);
        Sandbox.WriteTone(sys, 4800);
        var result = new CaptureResult(
            [new TrackResult(mic, Roles.Mic, 48_000, 1, 0.25f, 10), new TrackResult(sys, Roles.Sys, 48_000, 1, 0.25f, 10)],
            started, started.AddMinutes(10), null);
        // Something occupies the destination: the move fails after meta.json is written.
        var blocker = Path.Combine(sandbox.Config.Inbox, jobId);
        Directory.CreateDirectory(blocker);
        Assert.ThrowsAny<IOException>(() => JobWriter.Finalize(sandbox.Config, staging, jobId, result,
            "ms-teams.exe", "ms-teams", ["a note"], JobLanguage.Declared("en")));
        Directory.Delete(blocker);
        Age(mic, TimeSpan.FromMinutes(5));

        var outcome = Assert.Single(Recovery.RecoverOrphans(sandbox.Config, DateTimeOffset.UtcNow));

        Assert.Equal("moved", outcome.Action);
        using var meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(sandbox.Config.Inbox, jobId, "meta.json")));
        Assert.Equal("user", meta.RootElement.GetProperty("language_source").GetString());
        Assert.Equal("en", meta.RootElement.GetProperty("language").GetString());
        Assert.Equal("exact", meta.RootElement.GetProperty("time_source").GetString());
        Assert.Equal("ms-teams.exe", meta.RootElement.GetProperty("process_name").GetString());
    }

    [Fact]
    public void A_meta_whose_hash_does_not_match_is_not_trusted()
    {
        using var sandbox = new Sandbox();
        var staging = Orphan(sandbox, TimeSpan.FromSeconds(31), TrackFiles.Mic, TrackFiles.Sys);
        File.WriteAllText(Path.Combine(staging, "meta.json"),
            """{"tracks":[{"file":"mic.wav","sha256":"00"},{"file":"sys.wav","sha256":"00"}]}""");
        var outcome = Assert.Single(Recovery.RecoverOrphans(sandbox.Config, DateTimeOffset.UtcNow));
        Assert.Equal("recovered", outcome.Action);
    }

    [Fact]
    public void A_damaged_sys_track_does_not_cost_the_microphone()
    {
        using var sandbox = new Sandbox();
        var staging = Orphan(sandbox, TimeSpan.FromSeconds(31), TrackFiles.Mic);
        File.WriteAllBytes(Path.Combine(staging, TrackFiles.Sys), []);
        Age(Path.Combine(staging, TrackFiles.Sys), TimeSpan.FromMinutes(5));
        var jobId = Path.GetFileName(staging);

        var outcome = Assert.Single(Recovery.RecoverOrphans(sandbox.Config, DateTimeOffset.UtcNow));

        Assert.Equal("recovered", outcome.Action);
        var folder = Path.Combine(sandbox.Config.Inbox, jobId);
        using var meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "meta.json")));
        var track = Assert.Single(meta.RootElement.GetProperty("tracks").EnumerateArray().ToList());
        Assert.Equal(Roles.Single, track.GetProperty("role").GetString());
        Assert.False(File.Exists(Path.Combine(folder, TrackFiles.Sys)));
        Assert.True(File.Exists(Path.Combine(sandbox.Config.Tmp, $"{jobId}.sys.damaged.wav")));
    }

    [Fact]
    public void A_locked_queued_recording_stays_pending_until_recovery_can_withdraw_it()
    {
        using var sandbox = new Sandbox();
        var staging = Orphan(sandbox, TimeSpan.FromSeconds(31), TrackFiles.Mic);
        var id = Path.GetFileName(staging);
        var queued = Path.Combine(sandbox.Config.Inbox, id);
        FileOps.MoveDirectory(staging, queued);
        var result = JobWriter.Withdraw(sandbox.Config, id, (_, _) => throw new IOException("locked"));
        Assert.Equal(JobWriter.DiscardResult.Pending, result);
        Assert.True(File.Exists(Path.Combine(queued, TrackFiles.Mic)));
        Assert.True(JobWriter.DiscardRequested(staging));
        var outcome = Assert.Single(Recovery.RecoverOrphans(sandbox.Config, DateTimeOffset.UtcNow));
        Assert.Equal("deleted", outcome.Action);
        Assert.False(Directory.Exists(queued));
        Assert.False(JobWriter.DiscardRequested(staging));
    }

    [Fact]
    public void An_unknown_or_claimed_job_is_not_reported_as_deleted()
    {
        using var sandbox = new Sandbox();
        var id = JobId.Make(DateTimeOffset.UtcNow);
        Assert.Equal(JobWriter.DiscardResult.Failed, JobWriter.Withdraw(sandbox.Config, id));
        Directory.CreateDirectory(Path.Combine(sandbox.Config.JobsRoot, "processing", id));
        Assert.Equal(JobWriter.DiscardResult.AlreadyClaimed, JobWriter.Withdraw(sandbox.Config, id));
    }

    [Fact]
    public void The_request_survives_partial_removal_of_the_tombstone()
    {
        using var sandbox = new Sandbox();
        var staging = Orphan(sandbox, TimeSpan.FromSeconds(31), TrackFiles.Mic);
        Assert.False(JobWriter.Discard(staging, _ => false));
        File.Delete(Path.Combine(staging, JobWriter.DiscardedMarker));
        File.WriteAllBytes(Path.Combine(staging, JobWriter.OwnerMarker), []);
        var outcome = Assert.Single(Recovery.RecoverOrphans(sandbox.Config, DateTimeOffset.UtcNow));
        Assert.Equal("deleted", outcome.Action);
        Assert.False(Directory.Exists(staging));
    }

    [Fact]
    public void A_discard_whose_delete_fails_is_deleted_by_recovery_and_never_becomes_a_job()
    {
        using var sandbox = new Sandbox();
        var staging = Orphan(sandbox, TimeSpan.FromSeconds(31), TrackFiles.Mic, TrackFiles.Sys);

        // A file stays open: the delete fails, and so would any rename of the folder.
        Assert.False(JobWriter.Discard(staging, _ => false));

        Assert.True(File.Exists(Path.Combine(staging, JobWriter.DiscardedMarker)));
        Assert.False(File.Exists(Path.Combine(staging, JobWriter.OwnerMarker)));
        var outcome = Assert.Single(Recovery.RecoverOrphans(sandbox.Config, DateTimeOffset.UtcNow));
        Assert.Equal("deleted", outcome.Action);
        Assert.False(Directory.Exists(staging));
        Assert.Empty(Directory.EnumerateFileSystemEntries(sandbox.Config.Inbox));
    }

    [Fact]
    public void The_tombstone_wins_over_an_owner_marker_that_could_not_be_deleted()
    {
        using var sandbox = new Sandbox();
        var staging = Orphan(sandbox, TimeSpan.FromSeconds(31), TrackFiles.Mic);
        Assert.False(JobWriter.Discard(staging, _ => false));
        File.WriteAllBytes(Path.Combine(staging, JobWriter.OwnerMarker), []);   // the marker delete "failed"

        var outcome = Assert.Single(Recovery.RecoverOrphans(sandbox.Config, DateTimeOffset.UtcNow));

        Assert.Equal("deleted", outcome.Action);
        Assert.Empty(Directory.EnumerateFileSystemEntries(sandbox.Config.Inbox));
    }

    [Fact]
    public void Recovery_decides_the_minimum_length_from_the_audio_not_the_clock()
    {
        using var sandbox = new Sandbox();
        // 40 s of audio, but the file time is before the start in the job id: the clock stepped back.
        var (staging, _) = JobWriter.MakeStaging(sandbox.Config, DateTimeOffset.UtcNow);
        var mic = Path.Combine(staging, TrackFiles.Mic);
        Sandbox.WriteTone(mic, 40 * 48_000);
        File.SetLastWriteTimeUtc(mic, DateTime.UtcNow.AddHours(-1));

        var outcome = Assert.Single(Recovery.RecoverOrphans(sandbox.Config, DateTimeOffset.UtcNow));

        Assert.Equal("recovered", outcome.Action);
    }

    [Theory]
    [InlineData(5, 65)]
    [InlineData(65, 5)]
    [InlineData(5, 30)]
    [InlineData(65, 65)]
    [InlineData(5, 5)]
    public void Recovery_uses_the_longest_quiet_track(int mic, int meeting)
    {
        using var sandbox = new Sandbox();
        var staging = Orphan(sandbox, TimeSpan.FromSeconds(mic), TrackFiles.Mic);
        var sys = Path.Combine(staging, TrackFiles.Sys);
        Sandbox.WriteTone(sys, meeting * 16_000, rate: 16_000);
        Recovery.Outcome Recover() => Assert.Single(Recovery.RecoverOrphans(sandbox.Config, DateTimeOffset.UtcNow));
        Assert.Equal("skipped", Recover().Action);
        Age(sys, TimeSpan.FromMinutes(5));
        if (Math.Max(mic, meeting) < sandbox.Config.MinDurationS)
        {
            Assert.Equal("discarded", Recover().Action);
            return;
        }
        Assert.Equal("recovered", Recover().Action);
        var folder = Assert.Single(Directory.GetDirectories(sandbox.Config.Inbox));
        Assert.Equal(meeting * 16_000, WavWriter.ReadInfo(Path.Combine(folder, TrackFiles.Sys)).Frames);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "meta.json")));
        var meta = doc.RootElement;
        Assert.Equal(2, meta.GetProperty("tracks").GetArrayLength());
        Assert.Equal(TimeSpan.FromSeconds(Math.Max(mic, meeting)),
            meta.GetProperty("ended_at").GetDateTimeOffset() - meta.GetProperty("started_at").GetDateTimeOffset());
    }

    [Fact]
    public void Unknown_duration_cannot_authorize_deletion()
    {
        using var sandbox = new Sandbox();
        var staging = Orphan(sandbox, TimeSpan.FromSeconds(5), TrackFiles.Mic);
        var sys = Path.Combine(staging, TrackFiles.Sys);
        File.WriteAllBytes(sys, [1, 2, 3]);
        Age(sys, TimeSpan.FromMinutes(5));
        Assert.Equal("failed", Assert.Single(Recovery.RecoverOrphans(sandbox.Config, DateTimeOffset.UtcNow)).Action);
        Assert.True(File.Exists(sys));
    }

    [Fact]
    public void A_new_recording_is_excluded_from_an_earlier_recovery_pass()
    {
        using var sandbox = new Sandbox();
        var old = Orphan(sandbox, TimeSpan.FromSeconds(31), TrackFiles.Single);
        var candidates = new HashSet<string> { Path.GetFileName(old) };
        var current = Orphan(sandbox, TimeSpan.FromSeconds(5), TrackFiles.Mic);
        var results = Recovery.RecoverOrphans(sandbox.Config, DateTimeOffset.UtcNow, candidates: candidates);
        Assert.Equal(Path.GetFileName(old), Assert.Single(results).JobId);
        Assert.True(File.Exists(Path.Combine(current, TrackFiles.Mic)));
    }

    [Fact]
    public void Recovery_discards_a_short_recording_by_its_audio_length()
    {
        using var sandbox = new Sandbox();
        var staging = Orphan(sandbox, TimeSpan.FromSeconds(5), TrackFiles.Mic);
        var outcome = Assert.Single(Recovery.RecoverOrphans(sandbox.Config, DateTimeOffset.UtcNow));
        Assert.Equal("discarded", outcome.Action);
        Assert.False(Directory.Exists(staging));
    }

    [Fact]
    public void Discard_removes_the_whole_folder()
    {
        using var sandbox = new Sandbox();
        var staging = Orphan(sandbox, TimeSpan.FromSeconds(31), TrackFiles.Mic, TrackFiles.Sys);
        Assert.True(JobWriter.Discard(staging));
        Assert.False(Directory.Exists(staging));
        Assert.True(JobWriter.Discard(staging));
    }

    [Fact]
    public void A_crashed_in_person_capture_keeps_role_single()
    {
        using var sandbox = new Sandbox();
        Orphan(sandbox, TimeSpan.FromSeconds(31), TrackFiles.Single);
        Assert.Equal("recovered", Assert.Single(Recovery.RecoverOrphans(sandbox.Config, DateTimeOffset.UtcNow)).Action);
        var folder = Assert.Single(Directory.GetDirectories(sandbox.Config.Inbox));
        using var meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "meta.json")));
        Assert.Equal("single", meta.RootElement.GetProperty("tracks")[0].GetProperty("role").GetString());
    }

    [Fact]
    public void A_folder_that_still_receives_audio_is_left_alone()
    {
        using var sandbox = new Sandbox();
        var staging = Orphan(sandbox, TimeSpan.FromSeconds(31), TrackFiles.Mic);
        Age(Path.Combine(staging, TrackFiles.Mic), TimeSpan.FromSeconds(5));
        Assert.Equal("skipped", Assert.Single(Recovery.RecoverOrphans(sandbox.Config, DateTimeOffset.UtcNow)).Action);
        Assert.True(Directory.Exists(staging));
    }

    [Fact]
    public void A_folder_with_only_a_sys_track_is_never_deleted()
    {
        using var sandbox = new Sandbox();
        var staging = Orphan(sandbox, TimeSpan.FromSeconds(31), TrackFiles.Sys);
        Assert.Equal("left", Assert.Single(Recovery.RecoverOrphans(sandbox.Config, DateTimeOffset.UtcNow)).Action);
        Assert.True(File.Exists(Path.Combine(staging, TrackFiles.Sys)));
    }

    [Fact]
    public void A_folder_from_another_writer_is_ignored()
    {
        using var sandbox = new Sandbox();
        var staging = Orphan(sandbox, TimeSpan.FromSeconds(31), TrackFiles.Mic);
        File.Delete(Path.Combine(staging, JobWriter.OwnerMarker));
        Assert.Empty(Recovery.RecoverOrphans(sandbox.Config, DateTimeOffset.UtcNow));
        Assert.True(Directory.Exists(staging));
    }

    [Fact]
    public void The_active_recording_is_never_recovered()
    {
        using var sandbox = new Sandbox();
        var staging = Orphan(sandbox, TimeSpan.FromSeconds(31), TrackFiles.Mic);
        Assert.Empty(Recovery.RecoverOrphans(sandbox.Config, DateTimeOffset.UtcNow, activeStaging: staging));
    }
}

public class ProgressMonitorTests
{
    private static readonly TimeSpan T0 = TimeSpan.FromHours(3);
    private static TimeSpan At(int seconds) => T0 + TimeSpan.FromSeconds(seconds);

    [Fact]
    public void Frames_that_stop_for_20_seconds_finalize_the_job()
    {
        var monitor = new ProgressMonitor(hasSys: false);
        Assert.Equal(ProgressMonitor.Verdict.Ok, monitor.Check(T0, 100, 0, null));
        Assert.Equal(ProgressMonitor.Verdict.Ok, monitor.Check(At(5), 100, 0, null));
        Assert.Equal(ProgressMonitor.Verdict.Ok, monitor.Check(At(20), 100, 0, null));
        Assert.Equal(ProgressMonitor.Verdict.FinalizeStalled, monitor.Check(At(25), 100, 0, null));
    }

    [Fact]
    public void A_mic_only_capture_never_warns_about_the_meeting_app()
    {
        var monitor = new ProgressMonitor(hasSys: false);
        for (int s = 0; s <= 600; s += 5)
            Assert.Equal(ProgressMonitor.Verdict.Ok, monitor.Check(At(s), s + 1, 0, null));
    }

    [Fact]
    public void A_quiet_meeting_app_warns_once_after_two_minutes()
    {
        var monitor = new ProgressMonitor(hasSys: true);
        var verdicts = Enumerable.Range(0, 60)
            .Select(i => monitor.Check(At(i * 5), i + 1, 0, null)).ToList();
        Assert.Equal(1, verdicts.Count(v => v == ProgressMonitor.Verdict.WarnSysLost));
        Assert.Equal(ProgressMonitor.Verdict.WarnSysLost, verdicts[24]);
    }

    [Fact]
    public void A_write_error_stops_at_once() =>
        Assert.Equal(ProgressMonitor.Verdict.FinalizeWriteError,
                     new ProgressMonitor(true).Check(T0, 1, 1, "disk full"));

    [Fact]
    public void A_meeting_app_stream_error_warns_once_and_keeps_the_microphone()
    {
        var monitor = new ProgressMonitor(hasSys: true);
        Assert.Equal(ProgressMonitor.Verdict.WarnSysLost, monitor.Check(At(5), 1, 0, null, "device removed"));
        Assert.Equal(ProgressMonitor.Verdict.Ok, monitor.Check(At(10), 2, 0, null, "device removed"));
        Assert.Equal(ProgressMonitor.Verdict.Ok, monitor.Check(At(600), 3, 0, null, "device removed"));
    }
}
