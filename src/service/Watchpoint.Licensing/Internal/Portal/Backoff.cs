using System.Security.Cryptography;

namespace Watchpoint.Licensing.Internal.Portal;

/// <summary>When to call the portal again: the usual interval, doubled per failure up to a ceiling, a tenth either way.</summary>
internal static class Backoff
{
    public static TimeSpan After(TimeSpan usual, int failures, TimeSpan ceiling)
    {
        var doubled = usual * Math.Pow(2, Math.Min(failures, 16));
        var delay = doubled > ceiling ? ceiling : doubled;
        return delay * (0.9 + (RandomNumberGenerator.GetInt32(0, 2001) / 10000.0));
    }
}
