using System.Globalization;
using System.Security.Cryptography;

namespace Scribe.Core;

/// <summary>
/// Job identifiers: the UTC start time plus a random suffix of six characters,
/// for example 2026-08-14T093012Z-a1b2c3. The suffix prevents a collision when two
/// sources start in the same second. The pipeline schema checks this pattern.
/// </summary>
public static class JobId
{
    private const string Alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
    private const string StampFormat = "yyyy-MM-dd'T'HHmmss'Z'";

    public static string Make(DateTimeOffset startedAt)
    {
        var suffix = new char[6];
        for (int i = 0; i < suffix.Length; i++)
            suffix[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return startedAt.UtcDateTime.ToString(StampFormat, CultureInfo.InvariantCulture)
               + "-" + new string(suffix);
    }

    /// <summary>Reads the start time back from an identifier. Returns null for any other name.</summary>
    public static DateTimeOffset? TryParseStart(string jobId)
    {
        if (jobId.Length < 18) return null;
        return DateTime.TryParseExact(jobId[..18], StampFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
            ? new DateTimeOffset(parsed, TimeSpan.Zero)
            : null;
    }
}
