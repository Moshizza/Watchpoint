using Watchpoint.Kernel.Results;

namespace Watchpoint.Kernel.Time;

/// <summary>
/// How far back history is shown (spec LIC §10): a restricted site shows the last days only. Nothing is deleted. Every way a
/// person reads history asks it.
/// </summary>
public interface IHistoryWindow
{
    /// <summary>Gets the oldest time that is shown now, or <see langword="null"/> when all of it is.</summary>
    DateTimeOffset? OldestShown { get; }
}

/// <summary>The refusal of a read behind the history window.</summary>
public static class HistoryWindows
{
    /// <summary>The error code of the refusal (args: <c>from</c>, the oldest time shown).</summary>
    public const string Refused = "licensing.restricted.history";

    /// <summary>Refuses a read that starts before what is shown; it says nothing about what lies behind.</summary>
    /// <param name="window">The window, or <see langword="null"/> when nothing limits history.</param>
    /// <param name="from">The start of the read.</param>
    /// <returns>The refusal, or <see langword="null"/> when the read may go on.</returns>
    public static Error? Refuse(this IHistoryWindow? window, DateTimeOffset from) =>
        window?.OldestShown is { } oldest && from < oldest
            ? Error.Create(ErrorKind.Forbidden, Refused, ("from", oldest))
            : null;
}
