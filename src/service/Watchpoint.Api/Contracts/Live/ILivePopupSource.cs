using MessagePack;

namespace Watchpoint.Api.Contracts.Live;

/// <summary>
/// What a module shows on the screens of people without being asked (spec API §8.5 <c>popups</c>): an alarm, the cameras of an automation. The module says what is
/// open for a person now; the topic tells each session what comes and what goes.
/// </summary>
public interface ILivePopupSource
{
    /// <summary>Gets the kind of its popups, e.g. <c>alarm</c>.</summary>
    string Kind { get; }

    /// <summary>
    /// Raised after the popup of an id changed (<see langword="null"/>: any may have): it opened, was opened again for another reason, or went. Any thread, never under a
    /// lock that <see cref="OpenFor"/> takes.
    /// </summary>
    event Action<Guid?>? Changed;

    /// <summary>What is open for a person, with their rights as they are now.</summary>
    /// <param name="user">The person and their session.</param>
    /// <param name="id">Only the popup of this id; <see langword="null"/> for all.</param>
    /// <returns>The popups, at most one for an id.</returns>
    IReadOnlyList<LivePopup> OpenFor(ICurrentUser user, Guid? id = null);
}

/// <summary>A popup that is open.</summary>
/// <param name="Id">What it is about: a later one with the same id takes its place.</param>
/// <param name="Occasion">
/// Why it was opened, the same on every node of a cluster: a screen on which somebody closed it shows it again for another occasion only.
/// </param>
/// <param name="Restored">
/// The node found it when it started: it may be old. A screen keeps it when it had it, and does not open it.
/// </param>
public readonly record struct LivePopup(Guid Id, string Occasion, bool Restored = false);

/// <summary>Item of the <c>popups</c> topic (spec API §8.5).</summary>
/// <param name="Kind">The kind, e.g. <c>alarm</c>.</param>
/// <param name="Id">What it is about.</param>
/// <param name="Occasion">Why it was opened.</param>
/// <param name="Removed">Whether it goes: the reason is over, or the person may not see it any more.</param>
/// <param name="Restored">Whether it was open before the node started: a screen that did not have it leaves it closed.</param>
[MessagePackObject]
public sealed record PopupLiveItem(
    [property: Key(0)] string Kind,
    [property: Key(1)] Guid Id,
    [property: Key(2)] string Occasion,
    [property: Key(3)] bool Removed = false,
    [property: Key(4)] bool Restored = false);
