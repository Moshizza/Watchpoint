using Watchpoint.Kernel.Results;

namespace Watchpoint.Integrations.Contracts;

/// <summary>The errors of moving a camera (spec VID §7).</summary>
public static class PtzErrors
{
    /// <summary>Somebody else has the camera.</summary>
    public const string Locked = "video.ptz.locked";

    internal static Error LockedError(string by, DateTimeOffset until) => Error.Conflict(Locked, ("by", by), ("until", until.ToString("o")));
}
