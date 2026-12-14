using System.Text;
using System.Text.Json;

namespace Scribe.Core;

/// <summary>The language pin of a job and where it came from (meta.json language_source).</summary>
public sealed record JobLanguage(string Code, string Source)
{
    public static JobLanguage Declared(string code) => new(code, "user");
    public static JobLanguage Default(ScribeConfig config) => new(config.DefaultLanguage, "default");
}

/// <summary>
/// Emits the job folder contract (docs/ARCHITECTURE.md).
/// Assemble in .tmp/, write meta.json LAST, then rename into inbox/. A half-written folder
/// that the worker picks up gives a truncated transcript and no error, so the completion
/// signal must be indivisible.
/// </summary>
public static class JobWriter
{
    public const int SchemaVersion = 1;
    public const string Source = "windows";

    /// <summary>
    /// Marks a staging folder that this app created. .tmp/ is shared with "scribe process",
    /// and recovery must never touch another writer's folder.
    /// </summary>
    public const string OwnerMarker = ".scribe-capture-owner";

    public static (string Directory, string JobId) MakeStaging(ScribeConfig config,
                                                                DateTimeOffset startedAt)
    {
        var jobId = JobId.Make(startedAt);
        System.IO.Directory.CreateDirectory(config.Tmp);
        System.IO.Directory.CreateDirectory(config.Inbox);
        var staging = Path.Combine(config.Tmp, jobId);
        if (System.IO.Directory.Exists(staging))
            throw new IOException($"staging folder {staging} exists");
        System.IO.Directory.CreateDirectory(staging);
        File.WriteAllBytes(Path.Combine(staging, OwnerMarker), []);
        return (staging, jobId);
    }

    /// <summary>Finalizes a capture into inbox/. Returns the path of the job folder.</summary>
    public static string Finalize(ScribeConfig config, string staging, string jobId,
                                  CaptureResult result, string? processName, string? triggerApp,
                                  IReadOnlyList<string> notes, JobLanguage language,
                                  string timeSource = "exact")
    {
        var tracks = result.Tracks.Where(t => File.Exists(t.Path)).ToList();
        if (tracks.Count == 0)
            throw new InvalidOperationException($"{jobId} has no audio file");

        // Hard invariant: a one-track job carries role "single", never "mic". The pipeline
        // diarizes only when the roles are exactly ["single"]. A lone "mic" track validates,
        // archives and publishes, is never diarized, and every voice in the room becomes "Me".
        // A crash between the creation of mic.wav and sys.wav leaves exactly that case.
        if (tracks.Count == 1 && tracks[0].Role == Roles.Mic)
        {
            var single = Path.Combine(staging, TrackFiles.Single);
            FileOps.Retry(() => File.Move(tracks[0].Path, single), Thread.Sleep);
            tracks[0] = tracks[0] with { Path = single, Role = Roles.Single };
        }

        var meta = BuildMeta(jobId, result, tracks, processName, triggerApp, notes, language,
                             timeSource);
        // meta.json LAST: its presence is the completion signal.
        FileOps.AtomicWrite(Path.Combine(staging, "meta.json"), meta);
        var destination = Path.Combine(config.Inbox, jobId);
        FileOps.MoveDirectory(staging, destination);
        return destination;
    }

    internal static byte[] BuildMeta(string jobId, CaptureResult result,
                                     IReadOnlyList<TrackResult> tracks, string? processName,
                                     string? triggerApp, IReadOnlyList<string> notes,
                                     JobLanguage language, string timeSource)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            // Keys in alphabetical order, like the macOS app, so two jobs compare with diff.
            json.WriteStartObject();
            json.WriteString("ended_at", Time.Iso8601(result.EndedAt));
            json.WriteString("job_id", jobId);
            // "user": the language that the menu showed during the recording (W-08).
            // "default": nobody declared it (a recovered job). The pipeline then marks the
            // note language_uncertain, because this build has no language detector.
            json.WriteString("language", language.Code);
            json.WriteString("language_source", language.Source);
            if (notes.Count > 0) json.WriteString("notes", string.Join("; ", notes));
            if (processName is not null) json.WriteString("process_name", processName);
            json.WriteNumber("schema_version", SchemaVersion);
            json.WriteString("source", Source);
            json.WriteString("started_at", Time.Iso8601(result.StartedAt));
            json.WriteString("time_source", timeSource);
            json.WriteStartArray("tracks");
            foreach (var track in tracks)
            {
                json.WriteStartObject();
                json.WriteNumber("channels", track.Channels);
                json.WriteString("file", Path.GetFileName(track.Path));
                json.WriteString("role", track.Role);
                json.WriteNumber("sample_rate", track.SampleRate);
                json.WriteString("sha256", FileOps.Sha256(track.Path));
                json.WriteEndObject();
            }
            json.WriteEndArray();
            if (triggerApp is not null) json.WriteString("trigger_app", triggerApp);
            json.WriteEndObject();
        }
        buffer.Write(Encoding.UTF8.GetBytes("\n"));
        return buffer.ToArray();
    }

    /// <summary>
    /// Tombstone of a folder that the user discarded. Recovery checks it BEFORE the owner marker
    /// and deletes the folder: such a folder never becomes a job.
    /// </summary>
    public const string DiscardedMarker = ".scribe-capture-discarded";

    public enum DiscardResult { Deleted, Pending, Failed, AlreadyClaimed }

    // Keep an independent request outside the folder. A partial recursive delete
    // can remove a marker inside it before it encounters a file that is in use.
    private static string Request(string staging) =>
        Path.Combine(Path.GetDirectoryName(staging)!, ".discard-" + Path.GetFileName(staging));

    public static bool DiscardRequested(string staging) =>
        File.Exists(Request(staging)) || File.Exists(Path.Combine(staging, DiscardedMarker));

    private static void Mark(string path)
    {
        try { File.WriteAllBytes(path, []); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"cannot save discard request: {ex.GetType().Name}");
        }
    }

    private static bool ConfirmAbsent(string path)
    {
        try { File.GetAttributes(path); }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"cannot confirm deletion: {ex.GetType().Name}");
        }
        return false;
    }

    public static bool Discard(string staging) => DeleteCapture(staging) == DiscardResult.Deleted;

    internal static bool Discard(string staging, Func<string, bool> tryDelete) =>
        DeleteCapture(staging, tryDelete) == DiscardResult.Deleted;

    /// <summary>Persist cancellation before waiting for a device to release its files.</summary>
    public static void RequestDiscard(string staging)
    {
        Mark(Request(staging));
        Mark(Path.Combine(staging, DiscardedMarker));
    }

    public static DiscardResult DeleteCapture(string staging, Func<string, bool>? tryDelete = null)
    {
        if (ConfirmAbsent(staging)) return DiscardResult.Deleted;
        RequestDiscard(staging);
        try { File.Delete(Path.Combine(staging, OwnerMarker)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"cannot delete the owner marker: {ex.GetType().Name}");
        }
        if ((tryDelete?.Invoke(staging) ?? FileOps.TryDeleteDirectory(staging)) && ConfirmAbsent(staging))
        {
            try { File.Delete(Request(staging)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"cannot remove discard request: {ex.GetType().Name}");
            }
            return DiscardResult.Deleted;
        }
        return DiscardRequested(staging) ? DiscardResult.Pending : DiscardResult.Failed;
    }

    // The recorder can stop while the confirmation dialog is open. Only a
    // successful rename transfers ownership of a queued job back to the app.
    public static DiscardResult Withdraw(ScribeConfig config, string jobId) =>
        Withdraw(config, jobId, FileOps.MoveDirectory);

    internal static DiscardResult Withdraw(ScribeConfig config, string jobId, Action<string, string> move)
    {
        var staging = Path.Combine(config.Tmp, jobId);
        var inbox = Path.Combine(config.Inbox, jobId);
        if (!Directory.Exists(staging))
        {
            if (Directory.Exists(inbox)) Mark(Request(staging));
            try { move(inbox, staging); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"cannot withdraw {jobId}: {ex.GetType().Name}");
                if (Directory.Exists(inbox))
                {
                    Mark(Path.Combine(inbox, DiscardedMarker));
                    if (Directory.Exists(inbox) && (DiscardRequested(staging) ||
                        File.Exists(Path.Combine(inbox, DiscardedMarker)))) return DiscardResult.Pending;
                }
                var taken = new[] { "processing", "done", "failed" }
                    .Any(state => Directory.Exists(Path.Combine(config.JobsRoot, state, jobId)));
                return taken ? DiscardResult.AlreadyClaimed : DiscardResult.Failed;
            }
        }
        return DeleteCapture(staging);
    }
}
