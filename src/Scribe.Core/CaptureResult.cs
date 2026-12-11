using System.Globalization;

namespace Scribe.Core;

public static class TrackFiles
{
    public const string Mic = "mic.wav";
    public const string Sys = "sys.wav";
    public const string Single = "audio.wav";
}

public static class Roles
{
    public const string Mic = "mic";
    public const string Sys = "sys";
    public const string Single = "single";
}

/// <param name="Packets">Packets the stream delivered; -1 when not measured (a recovered job).</param>
/// <param name="Peak">Largest absolute sample before the Int16 clamp; 0 when not measured.</param>
public sealed record TrackResult(string Path, string Role, int SampleRate, int Channels,
                                 float Peak, long Packets);

/// <param name="WriteError">Errors of the capture (a stream that stopped, a file that did not close), or null.</param>
/// <param name="MeasuredSeconds">
/// Length on the monotonic performance counter. The wall clock can step during a meeting (sleep,
/// a time correction), so decisions use this value; StartedAt and EndedAt are for meta.json only.
/// </param>
/// <param name="Complete">False when a capture thread did not stop: its file can still change,
/// so the job must not be emitted. Recovery handles the folder later.</param>
public sealed record CaptureResult(IReadOnlyList<TrackResult> Tracks, DateTimeOffset StartedAt,
                                   DateTimeOffset EndedAt, string? WriteError,
                                   double? MeasuredSeconds = null, bool Complete = true)
{
    public TimeSpan Duration => EndedAt - StartedAt;

    public double Seconds => MeasuredSeconds ?? Duration.TotalSeconds;
}

public sealed record UserNotice(string Title, string Body);

/// <summary>
/// Turns the measurements of a finished capture into notes for meta.json and notices for the
/// user. Never trust a return code: a capture can start with no error and deliver silence for
/// the whole meeting, so the decision comes from the samples.
/// </summary>
public static class CaptureReview
{
    public static (List<string> Notes, List<UserNotice> Notices) Review(
        CaptureResult result, string? startupNote)
    {
        var notes = new List<string>();
        var notices = new List<UserNotice>();
        if (startupNote is not null) notes.Add(startupNote);

        // A recovered job has no measurements (Packets == -1). Say nothing rather than invent a level.
        foreach (var track in result.Tracks.Where(t => t.Packets >= 0))
        {
            if (track.Role == Roles.Sys && track.Packets == 0)
            {
                notes.Add("sys track received no audio packets: the meeting app played nothing, "
                          + "or the process capture failed");
                notices.Add(new("No audio from the meeting app",
                    "The other side was not captured. Check that the call plays on this PC."));
            }
            else if (track.Role == Roles.Sys && track.Peak == 0)
            {
                notes.Add("sys track is digitally silent");
                notices.Add(new("No audio from the meeting app",
                    "The other side was silent. Check that the call plays on this PC."));
            }
            else if (track.Role != Roles.Sys && track.Peak == 0)
            {
                notes.Add($"{track.Role} track is digitally silent: microphone privacy setting?");
                notices.Add(new("No audio from your microphone",
                    "Check Settings > Privacy & security > Microphone > Let desktop apps access your microphone."));
            }
        }

        var overloaded = result.Tracks.Where(t => t.Peak > 1.0f).ToList();
        foreach (var track in overloaded)
        {
            notes.Add(string.Format(CultureInfo.InvariantCulture,
                "{0} track overloaded: peak {1:0.00} ({2:0.0} dB over full scale); samples above "
                + "1.0 are clipped by the Int16 write. Another app's automatic gain control on "
                + "the shared input is the usual cause.",
                track.Role, track.Peak, 20 * Math.Log10(track.Peak)));
        }
        if (overloaded.Count > 0)
            notices.Add(new("Recording was too loud",
                "A track clipped. The transcript is usually still fine. The job note has the measured peak."));

        if (result.WriteError is not null)
        {
            notes.Add($"capture error: {result.WriteError}");
            notices.Add(new("Problem during the recording", result.WriteError));
        }
        return (notes, notices);
    }
}
