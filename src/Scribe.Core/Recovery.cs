using System.Text.Json;

namespace Scribe.Core;

/// <summary>
/// Finalizes recordings that were left in .tmp/: after an app crash, or after a job whose move
/// into inbox/ failed. The audio is written incrementally, so it is valid up to the crash.
/// Recovery saves the meeting instead of losing it. The app runs it at start and every
/// 10 minutes while it does not record.
/// Hard invariant: never delete a folder that still holds audio of a meeting.
/// </summary>
public static class Recovery
{
    /// <summary>A track written less than this long ago can still belong to a live recording.</summary>
    public static readonly TimeSpan QuietBeforeRecovery = TimeSpan.FromSeconds(60);

    public sealed record Outcome(string JobId, string Action, string? Detail = null);

    public static List<Outcome> RecoverOrphans(ScribeConfig config, DateTimeOffset now,
                                               string? activeStaging = null,
                                               IReadOnlySet<string>? candidates = null)
    {
        var outcomes = new List<Outcome>();
        if (!Directory.Exists(config.Tmp)) return outcomes;
        // A locked inbox folder can remain after a confirmed discard.
        if (Directory.Exists(config.Inbox))
        {
            foreach (var queued in Directory.EnumerateDirectories(config.Inbox))
            {
                var id = Path.GetFileName(queued);
                var staging = Path.Combine(config.Tmp, id);
                if (Directory.Exists(staging) || !File.Exists(Path.Combine(queued, JobWriter.OwnerMarker))) continue;
                if (!JobWriter.DiscardRequested(staging)
                    && !File.Exists(Path.Combine(queued, JobWriter.DiscardedMarker))) continue;
                var result = JobWriter.Withdraw(config, id);
                if (result == JobWriter.DiscardResult.Deleted)
                    outcomes.Add(new(id, "deleted", "discarded queued recording"));
            }
        }
        foreach (var entry in Directory.EnumerateDirectories(config.Tmp))
        {
            var name = Path.GetFileName(entry);
            if (candidates is not null && !candidates.Contains(name)) continue;
            if (activeStaging is not null
                && Path.GetFullPath(entry) == Path.GetFullPath(activeStaging)) continue;

            // A discard that could not delete everything at once (a file was open). The user chose
            // to delete it: delete it, before any check of the owner marker.
            if (JobWriter.DiscardRequested(entry))
            {
                if (JobWriter.Discard(entry)) outcomes.Add(new(name, "deleted", "discarded recording"));
                continue;
            }
            // Only folders that this app created. Never touch another writer's work.
            if (!File.Exists(Path.Combine(entry, JobWriter.OwnerMarker))) continue;
            try
            {
                outcomes.Add(RecoverOne(config, entry, name, now));
            }
            catch (Exception ex)
            {
                outcomes.Add(new(name, "failed", ex.Message));
            }
        }
        return outcomes;
    }

    private static Outcome RecoverOne(ScribeConfig config, string entry, string jobId,
                                      DateTimeOffset now)
    {
        // A finished job whose rename into inbox/ failed: meta.json is complete and its hashes
        // match the audio. Only finish the move. Rewriting meta.json would lose the declared
        // language, the notes, and the exact times.
        if (HasCompleteMeta(entry))
        {
            FileOps.MoveDirectory(entry, Path.Combine(config.Inbox, jobId));
            return new(jobId, "moved", "a finished job that was not moved into inbox/");
        }

        var micPath = Path.Combine(entry, TrackFiles.Mic);
        var sysPath = Path.Combine(entry, TrackFiles.Sys);
        var singlePath = Path.Combine(entry, TrackFiles.Single);
        // A crashed in-person capture wrote audio.wav, not mic.wav. Looking only for mic.wav
        // would discard it.
        bool micOnly = !File.Exists(micPath) && File.Exists(singlePath);
        var primary = micOnly ? singlePath : micPath;

        if (!File.Exists(primary))
        {
            var leftovers = Directory.EnumerateFiles(entry, "*.wav").Select(Path.GetFileName).ToList();
            if (leftovers.Count == 0)
            {
                FileOps.TryDeleteDirectory(entry);
                return new(jobId, "discarded", "no audio");
            }
            return new(jobId, "left", $"no primary track but holds {string.Join(", ", leftovers)}: left in .tmp/ for a human");
        }

        // Only a known set of quiet tracks can authorize an automatic discard.
        var files = Directory.GetFiles(entry, "*.wav");
        if (files.Any(path => path != primary && (micOnly || path != sysPath)))
            return new(jobId, "left", "unexpected tracks in .tmp/");
        var modified = new DateTimeOffset(files.Max(File.GetLastWriteTimeUtc), TimeSpan.Zero);
        if (now - modified < QuietBeforeRecovery)
            return new(jobId, "skipped", "written recently");

        // The length of the audio decides, never the wall clock: a clock that stepped during the
        // meeting must not delete it. The times below are for meta.json only.
        var audio = WavWriter.ReadInfo(primary);
        double seconds = audio.Frames / (double)audio.SampleRate;
        bool partial = false;
        if (!micOnly && files.Contains(sysPath))
        {
            try
            {
                var other = WavWriter.ReadInfo(sysPath);
                double meetingSeconds = other.Frames / (double)other.SampleRate;
                partial = Math.Min(seconds, meetingSeconds) < config.MinDurationS;
                seconds = Math.Max(seconds, meetingSeconds);
            }
            catch (InvalidDataException) when (seconds >= config.MinDurationS)
            {
                // Preserve the damaged file separately below.
            }
        }
        if (seconds < config.MinDurationS)
        {
            if (!FileOps.TryDeleteDirectory(entry))
                return new(jobId, "left", "could not remove a short recording");
            return new(jobId, "discarded", $"{seconds:0.0} s of audio, shorter than min_duration_s");
        }
        var started = JobId.TryParseStart(jobId) ?? modified - TimeSpan.FromSeconds(seconds);
        var ended = started + TimeSpan.FromSeconds(seconds);

        // Read the format from the files: the meta of a recovered job describes what is on disk.
        var notes = new List<string> { "finalized after an app crash" };
        if (partial) notes.Add("one track is shorter than the minimum duration");
        if (!micOnly && !files.Contains(sysPath)) notes.Add("the meeting track is missing");
        var tracks = new List<TrackResult>();
        var primaryInfo = WavWriter.RepairHeader(primary);
        tracks.Add(new(primary, micOnly ? Roles.Single : Roles.Mic, primaryInfo.SampleRate,
                       primaryInfo.Channels, Peak: 0, Packets: -1));
        if (!micOnly && File.Exists(sysPath))
        {
            try
            {
                var sysInfo = WavWriter.RepairHeader(sysPath);
                tracks.Add(new(sysPath, Roles.Sys, sysInfo.SampleRate, sysInfo.Channels, 0, -1));
            }
            // Damage only. A sharing violation (a scanner, the indexer) is a plain IOException:
            // it fails this pass, and the next pass tries again with sys.wav intact.
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
            {
                // A damaged sys.wav must not cost the microphone track. The file goes next to the
                // job folders in .tmp/, for a human, and never into the job. The job continues
                // with the microphone alone, which Finalize turns into role "single".
                var kept = Path.Combine(config.Tmp, $"{jobId}.sys.damaged.wav");
                FileOps.Retry(() => File.Move(sysPath, kept), Thread.Sleep);
                notes.Add($"sys.wav was damaged and left out ({ex.Message}); kept as {Path.GetFileName(kept)}");
            }
        }

        var result = new CaptureResult(tracks, started, ended, WriteError: null, MeasuredSeconds: seconds);
        JobWriter.Finalize(config, entry, jobId, result, processName: null, triggerApp: null,
                           notes: notes,
                           // Nobody can say now which language the menu showed: do not claim one.
                           language: JobLanguage.Default(config),
                           // Times come from the file system, not from observation. Say so.
                           timeSource: "derived-from-mtime");
        return new(jobId, "recovered", notes.Count > 1 ? "Check the incomplete track in the recording." : null);
    }

    /// <summary>True when meta.json parses and every track it lists exists with the listed SHA-256.</summary>
    internal static bool HasCompleteMeta(string folder)
    {
        var metaPath = Path.Combine(folder, "meta.json");
        if (!File.Exists(metaPath)) return false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
            if (!doc.RootElement.TryGetProperty("tracks", out var tracks)
                || tracks.ValueKind != JsonValueKind.Array || tracks.GetArrayLength() == 0) return false;
            foreach (var track in tracks.EnumerateArray())
            {
                var file = track.GetProperty("file").GetString();
                var hash = track.TryGetProperty("sha256", out var h) ? h.GetString() : null;
                if (file is null || hash is null) return false;
                var path = Path.Combine(folder, file);
                if (!File.Exists(path) || FileOps.Sha256(path) != hash) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or KeyNotFoundException
                                       or InvalidOperationException)
        {
            return false;
        }
    }
}
