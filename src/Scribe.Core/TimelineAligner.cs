namespace Scribe.Core;

/// <summary>
/// Places each capture packet at the position that its timestamp gives (decision W-01).
///
/// On macOS one aggregate device delivers both tracks in one callback, so they are aligned by
/// construction. On Windows the microphone and the process loopback are two independent WASAPI
/// streams. Two facts make a plain "append every packet" wrong:
///  1. The process loopback delivers NO packet while the target process renders nothing.
///     Appending would remove those silences, and the far end's speech would move earlier.
///  2. Each device has its own clock, so the sample counts of the two streams drift.
/// Every packet carries a performance-counter position in 100-ns units. Both streams share
/// that clock, so each track is written against it: a gap is filled with silence, and an
/// advance larger than the tolerance is cut. The drift of a track never exceeds the tolerance.
/// </summary>
public sealed class TimelineAligner
{
    private readonly long _originHns;
    private readonly int _sampleRate;
    private readonly long _toleranceFrames;
    private readonly long _maxGapFrames;
    private long _written;

    /// <param name="originHns">Time of frame 0 of the track, in 100-ns units of the performance counter.</param>
    /// <param name="toleranceFrames">Drift that is accepted before a correction. 20 ms at 48 kHz is 960.</param>
    /// <param name="maxGapFrames">
    /// The largest gap that the aligner fills with silence. A larger gap throws
    /// <see cref="GapTooLongException"/> and writes nothing. The microphone delivers packets
    /// all the time, so a long gap there means sleep or a dead device, not a quiet room.
    /// </param>
    public TimelineAligner(long originHns, int sampleRate, long toleranceFrames,
                           long maxGapFrames = long.MaxValue)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (toleranceFrames < 0) throw new ArgumentOutOfRangeException(nameof(toleranceFrames));
        _originHns = originHns;
        _sampleRate = sampleRate;
        _toleranceFrames = toleranceFrames;
        _maxGapFrames = maxGapFrames;
    }

    /// <summary>Frames placed so far, silence included.</summary>
    public long Written => _written;

    /// <summary>Frames that the stream delivered.</summary>
    public long DeliveredFrames { get; private set; }

    /// <summary>Silence frames inserted to fill gaps between packets (lead-in and end padding not included).</summary>
    public long InsertedFrames { get; private set; }

    /// <summary>
    /// Silence before the first packet. A device takes time to start (a Bluetooth headset can
    /// take more than 200 ms), and the origin is taken before the start: this is not lost audio.
    /// </summary>
    public long LeadInFrames { get; private set; }

    private bool _placedAny;

    /// <summary>Delivered frames that were dropped because the track was ahead of the clock.</summary>
    public long CutFrames { get; private set; }

    /// <summary>Silence frames to write before the packet, and frames to drop from its start.</summary>
    public readonly record struct Placement(long SilenceBefore, int SkipFrames)
    {
        public static readonly Placement AsIs = new(0, 0);
    }

    /// <summary>Frame index on the track timeline for a counter position.</summary>
    public long FrameAt(long hns) =>
        (long)Math.Round((hns - _originHns) * (double)_sampleRate / 10_000_000.0);

    /// <summary>Decides where a packet goes, and records it as placed.</summary>
    public Placement Place(long packetHns, int packetFrames)
    {
        if (packetFrames < 0) throw new ArgumentOutOfRangeException(nameof(packetFrames));
        var placement = Placement.AsIs;
        long delta = FrameAt(packetHns) - _written;
        if (delta > _toleranceFrames)
        {
            if (delta > _maxGapFrames)
                throw new GapTooLongException(delta / (double)_sampleRate);
            placement = new Placement(delta, 0);
        }
        else if (-delta > _toleranceFrames)
        {
            // Also drops packets that start before the origin, for example a packet that was
            // already in the buffer when recording started.
            placement = new Placement(0, (int)Math.Min(-delta, packetFrames));
        }
        DeliveredFrames += packetFrames;
        if (_placedAny) InsertedFrames += placement.SilenceBefore;
        else LeadInFrames += placement.SilenceBefore;
        _placedAny = true;
        CutFrames += placement.SkipFrames;
        _written += placement.SilenceBefore + (packetFrames - placement.SkipFrames);
        return placement;
    }

    /// <summary>
    /// Silence frames to append so that the track reaches the time <paramref name="hns"/>.
    /// At stop, both tracks are padded to the same end. Without this, a far end that was quiet
    /// at the end of the meeting gives a shorter sys.wav.
    /// </summary>
    public long PadTo(long hns)
    {
        long missing = FrameAt(hns) - _written;
        if (missing <= 0) return 0;
        _written += missing;
        return missing;
    }

    /// <summary>
    /// Records that the track was cut back to the time <paramref name="hns"/>. Returns the new
    /// frame count. After a microphone failure, the other track must not run past the stop.
    /// </summary>
    public long CutTo(long hns)
    {
        long end = Math.Max(0, FrameAt(hns));
        if (end < _written) _written = end;
        return _written;
    }
}

public sealed class GapTooLongException(double seconds)
    : IOException($"the stream stopped for {seconds:0} s (sleep, or a device that stopped)")
{
    public double Seconds { get; } = seconds;
}

/// <summary>
/// Gives a timeline position to packets that have no valid WASAPI timestamp (W-01).
/// The capture thread reads all queued packets of one wake-up, then calls this once. The last
/// packet ends about at the arrival time, and each packet starts where the next one minus its
/// own length starts. "Arrival minus the packet's own length" would give the same time to every
/// queued packet: the aligner would then insert silence before the first and drop the last.
/// The remaining error is the wake-up delay, which is the same for every packet of the batch.
/// </summary>
public static class StampEstimator
{
    /// <returns>The start position of each packet, in 100-ns units.</returns>
    public static long[] BackFromArrival(long arrivalHns, IReadOnlyList<int> frames, int sampleRate)
    {
        var starts = new long[frames.Count];
        long end = arrivalHns;
        for (int i = frames.Count - 1; i >= 0; i--)
        {
            end -= frames[i] * 10_000_000L / sampleRate;
            starts[i] = end;
        }
        return starts;
    }
}
