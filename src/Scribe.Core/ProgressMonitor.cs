namespace Scribe.Core;

/// <summary>
/// The recording watchdog, as pure logic so that tests can drive it with a fake clock.
/// It catches the silent failures: a write path that stopped (disk full), an input device
/// that disappeared (headset unplugged), and a meeting app that stopped giving audio.
/// The app calls Check every few seconds while it records.
/// </summary>
public sealed class ProgressMonitor
{
    public enum Verdict
    {
        Ok,
        /// <summary>Notify once: no audio from the meeting app for SysQuietLimit, or its stream failed.
        /// The microphone keeps recording: the room is still worth having.</summary>
        WarnSysLost,
        /// <summary>No new frames on the primary track for StallLimit: finalize the job.</summary>
        FinalizeStalled,
        /// <summary>The microphone stream failed (a write, a device, a gap): stop and finalize what is on disk.</summary>
        FinalizeWriteError,
    }

    public static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan SysQuietLimit = TimeSpan.FromMinutes(2);

    private readonly bool _hasSys;
    private long _lastFrames = -1;
    private TimeSpan? _stalledSince;
    private TimeSpan? _sysQuietSince;
    private bool _warnedSysLost;

    /// <param name="hasSys">False for a microphone-only capture: there is no meeting app to lose.</param>
    public ProgressMonitor(bool hasSys) => _hasSys = hasSys;

    /// <param name="now">A MONOTONIC time, for example Environment.TickCount64. The wall clock can
    /// step (sleep, a time correction) and give a false stall or hide a real one.</param>
    /// <param name="primaryFrames">Frames written on the microphone track.</param>
    /// <param name="sysWindowPeak">Peak of the sys track since the last check. The caller resets it after the call.</param>
    /// <param name="micError">The error that stopped the microphone stream, or null.</param>
    /// <param name="sysError">The error that stopped the meeting-app stream, or null.</param>
    public Verdict Check(TimeSpan now, long primaryFrames, float sysWindowPeak,
                         string? micError, string? sysError = null)
    {
        if (micError is not null) return Verdict.FinalizeWriteError;

        var verdict = Verdict.Ok;
        if (_hasSys && sysError is not null)
        {
            if (!_warnedSysLost)
            {
                _warnedSysLost = true;
                verdict = Verdict.WarnSysLost;
            }
        }
        else if (_hasSys)
        {
            if (sysWindowPeak > 0)
            {
                _sysQuietSince = null;
            }
            else if (_sysQuietSince is null)
            {
                _sysQuietSince = now;
            }
            else if (!_warnedSysLost && now - _sysQuietSince >= SysQuietLimit)
            {
                _warnedSysLost = true;
                verdict = Verdict.WarnSysLost;
            }
        }

        if (primaryFrames > _lastFrames)
        {
            _lastFrames = primaryFrames;
            _stalledSince = null;
            return verdict;
        }
        _stalledSince ??= now;
        return now - _stalledSince >= StallLimit ? Verdict.FinalizeStalled : verdict;
    }
}
