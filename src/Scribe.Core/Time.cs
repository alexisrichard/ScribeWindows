using System.Globalization;

namespace Scribe.Core;

/// <summary>Time formats of the job contract, and conversion of the performance counter.</summary>
public static class Time
{
    /// <summary>The ISO 8601 UTC form that meta.json and recording.json use, for example 2026-08-14T09:30:12Z.</summary>
    public static string Iso8601(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>
    /// Converts a performance-counter value (Stopwatch ticks) to 100-nanosecond units.
    /// WASAPI gives each capture packet a position in 100-ns units of the same counter
    /// (IAudioCaptureClient::GetBuffer, pu64QPCPosition), so both tracks share one clock.
    /// The division is split in two parts: ticks × 10^7 overflows a long after some days of uptime.
    /// </summary>
    public static long CounterToHns(long ticks, long frequency)
    {
        if (frequency <= 0) throw new ArgumentOutOfRangeException(nameof(frequency));
        long whole = ticks / frequency;
        long rest = ticks % frequency;
        return whole * 10_000_000L + rest * 10_000_000L / frequency;
    }
}
