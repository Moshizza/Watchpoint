using MessagePack;

namespace Watchpoint.Synoptics.Contracts;

/// <summary>Item of the <c>synoptics</c> topic (spec SYN §7.4): a plan the subscriber may open, or one they may not open any more.</summary>
/// <param name="Id">The plan.</param>
/// <param name="Version">The published version; 0 for a removal.</param>
/// <param name="View">
/// Of a plan named in the filter: what the subscriber would read now, as a stamp that changes when that does. Absent in a list
/// of all plans.
/// </param>
/// <param name="Removed">The plan is deleted or the subscriber may not open it any more: it is closed.</param>
[MessagePackObject]
public sealed record SynopticLiveItem(
    [property: Key(0)] Guid Id,
    [property: Key(1)] long Version,
    [property: Key(2)] string? View,
    [property: Key(3)] bool Removed);
