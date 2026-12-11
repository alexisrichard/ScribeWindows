using System.Buffers.Binary;

namespace Scribe.Core;

/// <summary>
/// Writes 16-bit PCM WAV incrementally, so a crash at minute 55 does not lose the meeting.
/// The header sizes are patched every few seconds of audio and at close; RepairHeader fixes a
/// file that a crash left with stale sizes.
///
/// Int16, not float32: float32 costs about 2 GB per hour of meeting, and the 32-bit RIFF size
/// wraps at about 3 hours. Int16 at 48 kHz mono reaches the RIFF limit after 12 hours; the
/// writer refuses to pass it, so that a header is never wrong.
///
/// The peak is measured BEFORE the Int16 clamp. A value above 1.0 means the track clipped:
/// another app's automatic gain control on a shared input can do this (D-24).
/// </summary>
public sealed class WavWriter : IDisposable
{
    public const int HeaderSize = 44;
    private const int PatchEverySeconds = 5;

    private readonly FileStream _stream;
    private readonly int _channels;
    private readonly int _sampleRate;
    private readonly long _maxDataBytes;
    private long _frames;
    private long _framesAtLastPatch;
    private float _peak;
    private float _windowPeak;
    private byte[] _scratch = new byte[8192];
    private bool _disposed;

    public WavWriter(string path, int sampleRate, int channels, long maxDataBytes = uint.MaxValue - 36)
    {
        if (channels < 1) throw new ArgumentOutOfRangeException(nameof(channels));
        _sampleRate = sampleRate;
        _channels = channels;
        _maxDataBytes = maxDataBytes;
        _stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        _stream.Write(BuildHeader(sampleRate, channels, dataBytes: 0));
        Path = path;
    }

    public string Path { get; }
    public int SampleRate => _sampleRate;
    public int Channels => _channels;

    /// <summary>Frames written so far, silence included.</summary>
    public long Frames => Interlocked.Read(ref _frames);

    /// <summary>Largest absolute sample value since the start, measured before the clamp.</summary>
    public float Peak => Volatile.Read(ref _peak);

    /// <summary>Largest absolute sample value since the last ResetWindowPeak. The watchdog uses it.</summary>
    public float WindowPeak => Volatile.Read(ref _windowPeak);

    public void ResetWindowPeak() => Volatile.Write(ref _windowPeak, 0f);

    /// <summary>The error of the last close, or null. The file can still hold valid audio.</summary>
    public string? CloseError { get; private set; }

    /// <summary>Writes interleaved float samples. The length must be a whole number of frames.</summary>
    public void WriteSamples(ReadOnlySpan<float> samples)
    {
        if (samples.Length % _channels != 0)
            throw new ArgumentException("sample count is not a whole number of frames", nameof(samples));
        if (samples.IsEmpty) return;
        int frames = samples.Length / _channels;
        EnsureRoom(frames);
        int bytes = samples.Length * 2;
        if (_scratch.Length < bytes) _scratch = new byte[bytes];
        float peak = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            float sample = samples[i];
            float magnitude = MathF.Abs(sample);
            if (magnitude > peak) peak = magnitude;
            short value = (short)Math.Clamp(MathF.Round(sample * 32767f), -32768f, 32767f);
            BinaryPrimitives.WriteInt16LittleEndian(_scratch.AsSpan(i * 2), value);
        }
        _stream.Write(_scratch, 0, bytes);
        if (peak > _peak) Volatile.Write(ref _peak, peak);
        if (peak > _windowPeak) Volatile.Write(ref _windowPeak, peak);
        Advance(frames);
    }

    /// <summary>Writes digital silence. The aligner uses it to fill a gap in the stream.</summary>
    public void WriteSilence(long frames)
    {
        if (frames <= 0) return;
        EnsureRoom(frames);
        long bytes = frames * _channels * 2;
        Array.Clear(_scratch);
        while (bytes > 0)
        {
            int chunk = (int)Math.Min(bytes, _scratch.Length);
            _stream.Write(_scratch, 0, chunk);
            bytes -= chunk;
        }
        Advance(frames);
    }

    /// <summary>Removes every frame after <paramref name="frames"/>. Nothing happens if the file is shorter.</summary>
    public void TruncateTo(long frames)
    {
        if (frames < 0 || frames >= _frames) return;
        _stream.SetLength(HeaderSize + frames * _channels * 2);
        _stream.Seek(0, SeekOrigin.End);
        Interlocked.Exchange(ref _frames, frames);
        PatchHeader();
    }

    private void EnsureRoom(long frames)
    {
        if ((_frames + frames) * _channels * 2 > _maxDataBytes)
            throw new IOException($"{System.IO.Path.GetFileName(Path)} reached the WAV size limit");
    }

    private void Advance(long frames)
    {
        Interlocked.Add(ref _frames, frames);
        if (_frames - _framesAtLastPatch >= (long)_sampleRate * PatchEverySeconds) PatchHeader();
    }

    private void PatchHeader()
    {
        long position = _stream.Position;
        long dataBytes = _frames * _channels * 2;
        _stream.Seek(0, SeekOrigin.Begin);
        _stream.Write(BuildHeader(_sampleRate, _channels, dataBytes));
        _stream.Seek(position, SeekOrigin.Begin);
        _stream.Flush(flushToDisk: true);
        _framesAtLastPatch = _frames;
    }

    /// <summary>
    /// Patches the header and ALWAYS releases the file, even on a full disk. A file handle that
    /// stays open would block the job, the discard, and the recovery.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            PatchHeader();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CloseError = $"{System.IO.Path.GetFileName(Path)}: header not updated: {ex.Message}";
        }
        finally
        {
            try
            {
                _stream.Dispose();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                CloseError ??= $"{System.IO.Path.GetFileName(Path)}: close failed: {ex.Message}";
            }
        }
    }

    public static byte[] BuildHeader(int sampleRate, int channels, long dataBytes)
    {
        var header = new byte[HeaderSize];
        var span = header.AsSpan();
        uint data = (uint)Math.Min(dataBytes, uint.MaxValue - 36);
        "RIFF"u8.CopyTo(span);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], data + 36);
        "WAVE"u8.CopyTo(span[8..]);
        "fmt "u8.CopyTo(span[12..]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(span[20..], 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(span[22..], (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(span[24..], (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(span[28..], (uint)(sampleRate * channels * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(span[32..], (ushort)(channels * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(span[34..], 16);
        "data"u8.CopyTo(span[36..]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[40..], data);
        return header;
    }

    public readonly record struct Info(int SampleRate, int Channels, long Frames);

    /// <summary>Reads the format of a file that this class wrote. The frame count comes from the file length.</summary>
    public static Info ReadInfo(string path)
    {
        using var stream = File.OpenRead(path);
        var header = new byte[HeaderSize];
        if (stream.Read(header) != HeaderSize || !header.AsSpan(0, 4).SequenceEqual("RIFF"u8)
            || !header.AsSpan(36, 4).SequenceEqual("data"u8))
            throw new InvalidDataException($"{path} is not a WAV file that scribe wrote");
        int rate = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(24));
        int channels = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(22));
        if (channels < 1 || rate < 1) throw new InvalidDataException($"{path} has an invalid header");
        long frames = (stream.Length - HeaderSize) / (channels * 2);
        return new Info(rate, channels, frames);
    }

    /// <summary>
    /// Sets the header sizes from the file length, and cuts a partial last frame. After a crash
    /// the sizes can be up to five seconds old; without this repair a reader stops early.
    /// </summary>
    public static Info RepairHeader(string path)
    {
        var info = ReadInfo(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        long dataBytes = info.Frames * info.Channels * 2;
        stream.SetLength(HeaderSize + dataBytes);
        stream.Write(BuildHeader(info.SampleRate, info.Channels, dataBytes));
        stream.Flush(flushToDisk: true);
        return info;
    }
}
