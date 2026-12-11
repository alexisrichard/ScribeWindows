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
            File.Move(tracks[0].Path, single);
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

    /// <summary>
    /// Panic path: no job, no residue. Returns true only if the folder is really gone, so that
    /// the app never says "nothing was saved" while audio remains.
    /// The tombstone goes in FIRST. Creating a new file works even while another file of the
    /// folder is open, where a rename of the folder does not. Whatever stays after a partial
    /// delete is deleted by the next recovery pass, and never recovered into a job.
    /// </summary>
    public static bool Discard(string staging) => Discard(staging, path => FileOps.TryDeleteDirectory(path));

    internal static bool Discard(string staging, Func<string, bool> tryDelete)
    {
        if (!System.IO.Directory.Exists(staging)) return true;
        try
        {
            File.WriteAllBytes(Path.Combine(staging, DiscardedMarker), []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"cannot write the discard tombstone of {staging}: {ex.Message}");
        }
        try
        {
            File.Delete(Path.Combine(staging, OwnerMarker));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"cannot delete the owner marker of {staging}: {ex.Message}");
        }
        if (tryDelete(staging)) return true;
        if (!File.Exists(Path.Combine(staging, DiscardedMarker)) && File.Exists(Path.Combine(staging, OwnerMarker)))
            Log.Error($"{staging} has no tombstone and keeps its owner marker: recovery can turn it into a job");
        return false;
    }
}
