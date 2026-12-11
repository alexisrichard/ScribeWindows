using System.Text;
using System.Text.Json;

namespace Scribe.Core;

/// <summary>
/// recording.json, the gate between capture and the pipeline. The worker does not start or
/// continue a job while it says "recording" (hard invariant: no transcription during a meeting).
/// The worker treats a file older than recording_state_ttl_s as "not recording", so a crashed
/// app cannot block the pipeline. The app must refresh updated_at while it records.
/// Contract: { "job_id": "...", "recording": true|false, "updated_at": "ISO 8601 UTC" }.
/// </summary>
public static class RecordingState
{
    public static void Write(string path, bool recording, string? jobId, DateTimeOffset now)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            if (jobId is not null) json.WriteString("job_id", jobId);
            json.WriteBoolean("recording", recording);
            json.WriteString("updated_at", Time.Iso8601(now));
            json.WriteEndObject();
        }
        buffer.Write(Encoding.UTF8.GetBytes("\n"));
        FileOps.AtomicWrite(path, buffer.ToArray());
    }
}
