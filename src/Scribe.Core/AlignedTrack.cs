namespace Scribe.Core;

/// <summary>
/// One track of a recording: a WAV file written against the shared clock.
/// The capture thread of the stream is the only caller of Append. Finish runs after that
/// thread has stopped. Other threads read the counters only.
/// </summary>
public sealed class AlignedTrack : IDisposable
{
    private readonly TimelineAligner _aligner;
    private readonly WavWriter _writer;
    private float[] _mono = new float[4096];
    private long _packets;
    private long _lastPacketTicks;
    private readonly long _originHns;
    private readonly Func<long>? _ceilingHns;

    public AlignedTrack(string path, string role, long originHns, int sampleRate,
                        long toleranceFrames, long maxGapFrames = long.MaxValue,
                        long maxDataBytes = uint.MaxValue - 36, Func<long>? ceilingHns = null)
    {
        _ceilingHns = ceilingHns;
        Role = role;
        _originHns = originHns;
        _writer = new WavWriter(path, sampleRate, channels: 1, maxDataBytes);
        _aligner = new TimelineAligner(originHns, sampleRate, toleranceFrames, maxGapFrames);
    }

    public string Role { get; }
    public string Path => _writer.Path;
    public int SampleRate => _writer.SampleRate;
    public long Frames => _writer.Frames;
    public float Peak => _writer.Peak;
    public float WindowPeak => _writer.WindowPeak;
    public void ResetWindowPeak() => _writer.ResetWindowPeak();

    /// <summary>Frames the stream delivered, silence before the first packet, silence inserted for gaps, frames cut. Read after Finish.</summary>
    public (long Delivered, long LeadIn, long Inserted, long Cut) Placement =>
        (_aligner.DeliveredFrames, _aligner.LeadInFrames, _aligner.InsertedFrames, _aligner.CutFrames);

    /// <summary>
    /// How far a packet may be past the ceiling track before it is refused. The microphone can
    /// stall up to the watchdog limit (20 s) before the job is finalized; 30 s is above it.
    /// </summary>
    public static readonly long CeilingSlackHns = 30 * 10_000_000L;

    /// <summary>Clock position of the end of what is written. After a stream error this is where the track stops.</summary>
    public long EndHns => _originHns + Frames * 10_000_000L / SampleRate;

    /// <summary>Number of packets the stream delivered. Zero for a whole meeting means the capture saw nothing.</summary>
    public long Packets => Interlocked.Read(ref _packets);

    /// <summary>Environment.TickCount64 at the last packet, or 0.</summary>
    public long LastPacketTicks => Interlocked.Read(ref _lastPacketTicks);

    /// <summary>
    /// Adds one packet at its position on the shared clock. <paramref name="interleaved"/> holds
    /// frames × channels samples; an empty span with frames &gt; 0 means a packet that WASAPI
    /// marked silent.
    /// </summary>
    public void Append(long packetHns, ReadOnlySpan<float> interleaved, int frames, int channels)
    {
        // The meeting app has no gap limit of its own (the far end can be quiet for long), but it
        // can never be far past the microphone. After a sleep that the app did not see, this
        // stops a fill of hours of zeros.
        if (_ceilingHns is not null && packetHns > _ceilingHns() + CeilingSlackHns)
            throw new GapTooLongException((packetHns - _ceilingHns()) / 10_000_000.0);
        Interlocked.Increment(ref _packets);
        Interlocked.Exchange(ref _lastPacketTicks, Environment.TickCount64);
        var placement = _aligner.Place(packetHns, frames);
        _writer.WriteSilence(placement.SilenceBefore);
        int kept = frames - placement.SkipFrames;
        if (kept <= 0) return;
        if (interleaved.IsEmpty)
        {
            _writer.WriteSilence(kept);
            return;
        }
        if (_mono.Length < kept) _mono = new float[kept];
        Downmix(interleaved[(placement.SkipFrames * channels)..], channels, _mono.AsSpan(0, kept));
        _writer.WriteSamples(_mono.AsSpan(0, kept));
    }

    /// <summary>
    /// Pads the track with silence up to the stop time, then ALWAYS closes the file.
    /// Returns an error text, or null. A full disk can make the padding fail; the audio before
    /// it stays valid, and the file is released either way.
    /// </summary>
    public string? Finish(long stopHns)
    {
        string? error = null;
        try
        {
            _writer.WriteSilence(_aligner.PadTo(stopHns));
            // Both tracks end at the same stop. After a microphone failure the stop is the end of
            // the microphone track, and the other track can be past it.
            _writer.TruncateTo(_aligner.CutTo(stopHns));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"{Role} track: end padding not written: {ex.Message}";
        }
        finally
        {
            _writer.Dispose();
        }
        return error ?? _writer.CloseError;
    }

    public void Dispose() => _writer.Dispose();

    /// <summary>Averages the channels of each frame into one mono sample.</summary>
    public static void Downmix(ReadOnlySpan<float> interleaved, int channels, Span<float> mono)
    {
        if (channels < 1) throw new ArgumentOutOfRangeException(nameof(channels));
        if (interleaved.Length < mono.Length * channels)
            throw new ArgumentException("not enough samples for the requested frames");
        if (channels == 1)
        {
            interleaved[..mono.Length].CopyTo(mono);
            return;
        }
        for (int frame = 0; frame < mono.Length; frame++)
        {
            float sum = 0f;
            int start = frame * channels;
            for (int c = 0; c < channels; c++) sum += interleaved[start + c];
            mono[frame] = sum / channels;
        }
    }
}
