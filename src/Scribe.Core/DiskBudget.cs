namespace Scribe.Core;

/// <summary>Reserve room for headers and metadata. Warn once at each threshold.</summary>
public sealed class DiskBudget
{
    public const long Reserve = 64L * 1024 * 1024;
    private int _threshold = 10;

    public int? Check(long available, long bytesPerSecond)
    {
        if (available < 0 || bytesPerSecond <= 0 || _threshold == 0) return null;
        long seconds = Math.Max(0, available - Reserve) / bytesPerSecond;
        if (seconds > _threshold * 60) return null;
        _threshold = seconds <= 120 ? 0 : 2;
        return (int)(seconds / 60);
    }
}
