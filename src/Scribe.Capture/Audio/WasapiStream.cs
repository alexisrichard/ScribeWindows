using System.Diagnostics;
using System.Runtime.InteropServices;
using Scribe.Capture.Interop;
using Scribe.Core;

namespace Scribe.Capture.Audio;

/// <summary>
/// One WASAPI capture stream on its own MTA thread. Every COM object of the stream is created,
/// used and released on that thread. Each packet goes to an AlignedTrack with its
/// performance-counter position, so that the two tracks of a job share one clock.
/// </summary>
internal sealed class WasapiStream
{
    public const int SampleRate = 48_000;
    private const long BufferHns = 1_000_000; // 100 ms

    private readonly string _name;
    private readonly Func<IAudioClient> _activate;
    private readonly bool _loopback;
    private readonly int _channels;
    private readonly AlignedTrack _track;
    private readonly ManualResetEventSlim _started = new();
    private volatile bool _stopRequested;
    private Thread? _thread;
    private Exception? _startError;
    private long _estimatedStamps;

    /// <param name="activate">Creates a new IAudioClient. Called on the stream thread, once per format attempt.</param>
    public WasapiStream(string name, Func<IAudioClient> activate, bool loopback, int channels,
                        AlignedTrack track)
    {
        _name = name;
        _activate = activate;
        _loopback = loopback;
        _channels = channels;
        _track = track;
    }

    public AlignedTrack Track => _track;

    /// <summary>Description of the format that Initialize accepted, for the log and the self-test.</summary>
    public string Format { get; private set; } = "not started";

    /// <summary>Packets whose position came from the arrival time, because WASAPI gave no valid timestamp.</summary>
    public long EstimatedStamps => Interlocked.Read(ref _estimatedStamps);

    /// <summary>The error that stopped the stream after a good start, for example a full disk.</summary>
    public string? Error { get; private set; }

    /// <summary>Starts the thread and waits until the stream runs. Throws if it cannot start.</summary>
    public void Start(TimeSpan timeout, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var registration = cancellation.Register(() => _stopRequested = true);
        _thread = new Thread(Run) { IsBackground = true, Name = $"capture-{_name}" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        if (!_started.Wait(timeout, cancellation))
        {
            _stopRequested = true;
            throw new TimeoutException($"{_name} stream did not start");
        }
        if (_startError is not null)
            throw new InvalidOperationException($"{_name} stream did not start: {_startError.Message}", _startError);
    }

    /// <summary>
    /// Stops the stream and waits for its thread. Returns false if the thread did not stop:
    /// its file can still change, so the caller must not close it or emit the job.
    /// </summary>
    public bool Stop(TimeSpan timeout)
    {
        _stopRequested = true;
        if (_thread is null || _thread.Join(timeout)) return true;
        // The thread is late. Hand the file over to it: when it ends, it closes the track, so the
        // file does not stay open until a garbage collection and recovery can read it.
        // If the thread ended between the Join and this line, it is a normal stop after all.
        return Interlocked.CompareExchange(ref _state, Abandoned, Running) == Ended;
    }

    private const int Running = 0, Ended = 1, Abandoned = 2;
    private int _state = Running;

    private void Run()
    {
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        using var packetReady = new AutoResetEvent(false);
        WaveFormatEx format;
        try
        {
            if (_stopRequested) throw new OperationCanceledException();
            (client, format) = Initialize();
            AudClnt.Check(client.SetEventHandle(packetReady.SafeWaitHandle.DangerousGetHandle()), "SetEventHandle");
            var iid = AudClnt.IidAudioCaptureClient;
            AudClnt.Check(client.GetService(ref iid, out var service), "GetService");
            capture = (IAudioCaptureClient)service;
            // A device can finish its asynchronous activation after the user cancels.
            if (_stopRequested) throw new OperationCanceledException();
            AudClnt.Check(client.Start(), "IAudioClient.Start");
        }
        catch (Exception ex)
        {
            _startError = ex;
            Release(capture, client);
            _started.Set();
            if (Interlocked.CompareExchange(ref _state, Ended, Running) == Abandoned) _track.Dispose();
            return;
        }
        _started.Set();
        Log.Info($"{_name} stream started: {Format}");

        var batch = new PacketBatch(format.Channels);
        try
        {
            while (!_stopRequested)
            {
                packetReady.WaitOne(100);
                Drain(capture, format, batch);
            }
            // The packets that arrived since the last wake-up belong to the meeting too.
            Drain(capture, format, batch);
        }
        catch (Exception ex)
        {
            // Disk full, device removed, a gap after sleep: keep what is on disk.
            // The watchdog reads Error and decides.
            Error = $"{_name} stream stopped: {ex.Message}";
            Log.Error(Error);
        }
        finally
        {
            try { client.Stop(); } catch (COMException) { }
            Release(capture, client);
            if (Interlocked.CompareExchange(ref _state, Ended, Running) == Abandoned)
            {
                Log.Warn($"{_name} thread ended after the stop gave up on it: closing its file");
                _track.Dispose();
            }
        }
    }

    /// <summary>
    /// Reads every queued packet into memory and releases each WASAPI buffer at once, then writes
    /// the batch. Two reasons: a packet without a valid timestamp is dated from the position of
    /// the packets behind it (StampEstimator), and a slow disk never holds a device buffer.
    /// </summary>
    private void Drain(IAudioCaptureClient capture, WaveFormatEx format, PacketBatch batch)
    {
        batch.Clear();
        while (true)
        {
            AudClnt.Check(capture.GetNextPacketSize(out uint next), "GetNextPacketSize");
            if (next == 0) break;
            AudClnt.Check(capture.GetBuffer(out var data, out uint frames, out uint flags,
                                            out _, out ulong qpcPosition), "GetBuffer");
            try
            {
                bool stampValid = (flags & AudClnt.BufferFlagsTimestampError) == 0 && qpcPosition != 0;
                bool silent = (flags & AudClnt.BufferFlagsSilent) != 0;
                batch.Add(data, (int)frames, silent, stampValid ? (long)qpcPosition : null,
                          format.FormatTag == AudClnt.WaveFormatIeeeFloat);
            }
            finally
            {
                AudClnt.Check(capture.ReleaseBuffer(frames), "ReleaseBuffer");
            }
        }
        if (batch.Count == 0) return;

        long arrival = Time.CounterToHns(Stopwatch.GetTimestamp(), Stopwatch.Frequency);
        var estimated = StampEstimator.BackFromArrival(arrival, batch.Frames, SampleRate);
        for (int i = 0; i < batch.Count; i++)
        {
            var packet = batch[i];
            long hns = packet.Hns ?? estimated[i];
            if (packet.Hns is null) Interlocked.Increment(ref _estimatedStamps);
            _track.Append(hns, packet.Silent ? ReadOnlySpan<float>.Empty : batch.Samples(i),
                          packet.Frames, format.Channels);
        }
    }

    /// <summary>The packets of one wake-up, copied out of the WASAPI buffers as float samples.</summary>
    private sealed class PacketBatch(int channels)
    {
        public readonly record struct Packet(int Frames, bool Silent, long? Hns, int Offset);

        private readonly List<Packet> _packets = [];
        private readonly List<int> _frames = [];
        private float[] _samples = new float[SampleRate * channels];
        private short[] _shorts = new short[SampleRate * channels];
        private int _used;

        public int Count => _packets.Count;
        public IReadOnlyList<int> Frames => _frames;
        public Packet this[int index] => _packets[index];
        public ReadOnlySpan<float> Samples(int index) =>
            _samples.AsSpan(_packets[index].Offset, _packets[index].Frames * channels);

        public void Clear()
        {
            _packets.Clear();
            _frames.Clear();
            _used = 0;
        }

        public void Add(IntPtr data, int frames, bool silent, long? hns, bool isFloat)
        {
            int count = frames * channels;
            if (!silent && count > 0)
            {
                if (_samples.Length < _used + count) Array.Resize(ref _samples, (_used + count) * 2);
                if (isFloat)
                {
                    Marshal.Copy(data, _samples, _used, count);
                }
                else
                {
                    if (_shorts.Length < count) _shorts = new short[count];
                    Marshal.Copy(data, _shorts, 0, count);
                    for (int i = 0; i < count; i++) _samples[_used + i] = _shorts[i] / 32768f;
                }
            }
            _packets.Add(new Packet(frames, silent || count == 0, hns, _used));
            _frames.Add(frames);
            if (!silent) _used += count;
        }
    }

    /// <summary>
    /// Asks for 48 kHz float first: float keeps samples above full scale, so the app can measure
    /// an overload (D-24). AUTOCONVERTPCM makes Windows convert the rate and the channels.
    /// If the device refuses, 16-bit PCM is the fallback. Each attempt uses a new client.
    /// </summary>
    private (IAudioClient, WaveFormatEx) Initialize()
    {
        uint flags = AudClnt.StreamFlagsEventCallback | AudClnt.StreamFlagsAutoConvertPcm
                     | AudClnt.StreamFlagsSrcDefaultQuality;
        if (_loopback) flags |= AudClnt.StreamFlagsLoopback;
        var attempts = new[]
        {
            WaveFormatEx.Create(AudClnt.WaveFormatIeeeFloat, SampleRate, _channels, 32),
            WaveFormatEx.Create(AudClnt.WaveFormatPcm, SampleRate, _channels, 16),
        };
        var errors = new List<string>();
        foreach (var format in attempts)
        {
            var client = _activate();
            IntPtr formatPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WaveFormatEx>());
            try
            {
                Marshal.StructureToPtr(format, formatPtr, false);
                int hr = client.Initialize(AudClnt.ShareModeShared, flags, BufferHns, 0, formatPtr, IntPtr.Zero);
                if (hr >= 0)
                {
                    Format = $"{(format.FormatTag == AudClnt.WaveFormatIeeeFloat ? "float32" : "int16")} "
                             + $"{format.SamplesPerSec} Hz {format.Channels} ch";
                    return (client, format);
                }
                errors.Add($"{format.BitsPerSample}-bit: 0x{hr:X8}");
                Marshal.ReleaseComObject(client);
            }
            finally
            {
                Marshal.FreeHGlobal(formatPtr);
            }
        }
        throw new InvalidOperationException($"no format accepted ({string.Join(", ", errors)})");
    }

    private static void Release(params object?[] objects)
    {
        foreach (var item in objects)
            if (item is not null && Marshal.IsComObject(item)) Marshal.ReleaseComObject(item);
    }
}
