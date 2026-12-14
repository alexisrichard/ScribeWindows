using System.Diagnostics;
using Scribe.Core;

namespace Scribe.Capture.Audio;

/// <summary>
/// One recording: a microphone stream, plus a process-tree stream unless the capture is
/// microphone only. Both tracks share one origin on the performance counter (decision W-01).
/// </summary>
internal sealed class CaptureEngine
{
    private const long ToleranceFrames = WasapiStream.SampleRate / 50; // 20 ms
    // The microphone delivers packets all the time, muted or not. A longer gap means sleep or a
    // device that stopped. Filling it would write hours of zeros; the job is finalized instead.
    private const long MicMaxGapFrames = WasapiStream.SampleRate * 60L;
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(10);

    private WasapiStream? _mic;
    private WasapiStream? _sys;
    private DateTimeOffset _startedAt;
    private long _originHns;

    public bool IsRunning => _mic is not null;
    public bool IsMicOnly => _sys is null;
    public DateTimeOffset StartedAt => _startedAt;

    public long PrimaryFrames => _mic?.Track.Frames ?? 0;
    public float SysWindowPeak => _sys?.Track.WindowPeak ?? 0;
    public void ResetSysWindowPeak() => _sys?.Track.ResetWindowPeak();
    public string? MicError => _mic?.Error;
    public string? SysError => _sys?.Error;

    /// <summary>Starts the capture into <paramref name="staging"/>. A null target means microphone only.</summary>
    public async Task StartAsync(string staging, CaptureTarget? target, DateTimeOffset startedAt,
                                 CancellationToken cancellation, bool allowMicrophoneOnly)
    {
        if (IsRunning) throw new InvalidOperationException("already recording");
        WasapiStream? mic = null;
        WasapiStream? sys = null;
        _startedAt = startedAt;

        void StartMicrophone()
        {
            _originHns = Now();
            var track = new AlignedTrack(Path.Combine(staging, target is null ? TrackFiles.Single : TrackFiles.Mic),
                                         target is null ? Roles.Single : Roles.Mic,
                                         _originHns, WasapiStream.SampleRate, ToleranceFrames, MicMaxGapFrames);
            mic = new WasapiStream("mic", () => AudioActivation.DefaultMicrophone(out _),
                                   loopback: false, channels: 1, track);
            mic.Start(StartTimeout, cancellation);
        }

        void StartMeeting()
        {
            // The meeting app can be quiet. The microphone sets the ceiling for its timeline.
            var track = new AlignedTrack(Path.Combine(staging, TrackFiles.Sys), Roles.Sys,
                                         _originHns, WasapiStream.SampleRate, ToleranceFrames,
                                         ceilingHns: () => mic!.Track.EndHns);
            sys = new WasapiStream("sys", () => AudioActivation.ProcessTree(target!.ProcessId, StartTimeout),
                                   loopback: true, channels: 2, track);
            sys.Start(StartTimeout, cancellation);
        }

        void ReleaseMicrophone()
        {
            if (mic is not null && mic.Stop(StopTimeout)) mic.Track.Dispose();
        }

        void ReleaseMeeting()
        {
            var stream = sys;
            sys = null;
            if (stream is null || !stream.Stop(StopTimeout)) return;
            stream.Track.Dispose();
            // A failed activation can leave an empty WAV header. Recovery must not
            // mistake that header for a second track.
            if (stream.Track.Frames == 0)
            {
                try { File.Delete(stream.Track.Path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Warn("could not remove empty meeting track");
                }
            }
        }

        await CaptureStartup.OpenAsync(StartMicrophone, target is null ? null : StartMeeting,
                                       ReleaseMicrophone, ReleaseMeeting, cancellation,
                                       allowMicrophoneOnly).ConfigureAwait(false);
        _mic = mic;
        _sys = sys;
    }

    /// <summary>
    /// Stops both streams, pads both tracks to the same end, and closes the files. It never
    /// throws and ALWAYS leaves the engine idle, so that Stop, Quit and the panic shortcut keep
    /// working after a full disk. Errors go into the result.
    /// </summary>
    public (CaptureResult Result, string Formats, long EstimatedStamps, IReadOnlyList<TrackPlacement> Placements) Stop()
    {
        var mic = _mic ?? throw new InvalidOperationException("not recording");
        var sys = _sys;
        _mic = null;
        _sys = null;

        var errors = new List<string>();
        bool complete = true;
        bool micStopped = mic.Stop(StopTimeout);
        bool sysStopped = sys?.Stop(StopTimeout) ?? true;
        var endedAt = DateTimeOffset.UtcNow;
        long stop = Now();
        // After a microphone error the recording ended where the microphone track ends. Padding
        // to "now" would add the time of the failure (for example a night of sleep) as silence.
        if (mic.Error is not null) stop = Math.Min(stop, mic.Track.EndHns);

        if (mic.Error is not null) errors.Add(mic.Error);
        if (sys?.Error is not null) errors.Add(sys.Error);
        if (micStopped) AddError(errors, mic.Track.Finish(stop));
        else { complete = false; errors.Add("the microphone thread did not stop"); }
        if (sys is not null)
        {
            if (sysStopped) AddError(errors, sys.Track.Finish(stop));
            else { complete = false; errors.Add("the meeting-app thread did not stop"); }
        }

        var tracks = new List<TrackResult> { Describe(mic) };
        if (sys is not null) tracks.Add(Describe(sys));
        var formats = $"mic {mic.Format}" + (sys is null ? "" : $", sys {sys.Format}");
        long estimated = mic.EstimatedStamps + (sys?.EstimatedStamps ?? 0);
        var placements = new List<TrackPlacement> { TrackPlacement.Of(mic.Track) };
        if (sys is not null) placements.Add(TrackPlacement.Of(sys.Track));
        var result = new CaptureResult(tracks, _startedAt, endedAt,
                                       errors.Count == 0 ? null : string.Join("; ", errors),
                                       MeasuredSeconds: (stop - _originHns) / 10_000_000.0,
                                       Complete: complete);
        return (result, formats, estimated, placements);
    }

    private static void AddError(List<string> errors, string? error)
    {
        if (error is not null) errors.Add(error);
    }

    private static long Now() => Time.CounterToHns(Stopwatch.GetTimestamp(), Stopwatch.Frequency);

    private static TrackResult Describe(WasapiStream stream) =>
        new(stream.Track.Path, stream.Track.Role, stream.Track.SampleRate, 1, stream.Track.Peak,
            stream.Track.Packets);
}

/// <summary>What the aligner did with the packets of one track, in seconds.</summary>
internal sealed record TrackPlacement(string Role, double Delivered, double LeadIn, double Inserted, double Cut)
{
    public static TrackPlacement Of(AlignedTrack track)
    {
        var (delivered, leadIn, inserted, cut) = track.Placement;
        double rate = track.SampleRate;
        return new(track.Role, delivered / rate, leadIn / rate, inserted / rate, cut / rate);
    }

    public override string ToString() => string.Format(System.Globalization.CultureInfo.InvariantCulture,
        "{0} delivered {1:0.0} s, lead-in {2:0.00} s, inserted silence {3:0.0} s, cut {4:0.00} s",
        Role, Delivered, LeadIn, Inserted, Cut);
}
