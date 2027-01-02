using Watchpoint.Model.Contracts;

namespace Watchpoint.Federation.Contracts;

/// <summary>
/// What a child sends to its central site (spec FED §6), chosen at the child. Which devices and locations it is about is no part of it: that is what the identity
/// of the link may see (§7), so that one place answers what the other site sees.
/// </summary>
public sealed record FederationFilter
{
    /// <summary>The most events for each second of the child's time.</summary>
    public const int MaxEventsPerSecond = 5_000;

    /// <summary>The most states of devices in a second.</summary>
    public const int MaxStatesPerSecond = 5_000;

    /// <summary>Gets the alarms; <see langword="null"/> for none.</summary>
    public FederationAlarmFilter? Alarms { get; init; }

    /// <summary>Gets the events; <see langword="null"/> for none.</summary>
    public FederationEventFilter? Events { get; init; }

    /// <summary>Gets the states of devices; <see langword="null"/> for none.</summary>
    public FederationStateFilter? States { get; init; }

    /// <summary>Gets a value indicating whether a summary of the health of this site is sent.</summary>
    public bool Health { get; init; }

    /// <summary>Gets a value indicating whether personal data goes along, as far as the identity of the link may see it. Otherwise it never leaves the site.</summary>
    public bool PersonalData { get; init; }

    /// <summary>Gets how many events of one second are sent at most; the others are counted. Alarms and what is severe are never left out.</summary>
    public int EventsPerSecond { get; init; } = 200;

    /// <summary>Gets how many states are sent in a second at most; a device waits for its turn and is then sent as it is.</summary>
    public int StatesPerSecond { get; init; } = 500;
}

/// <summary>Which alarms a child sends.</summary>
public sealed record FederationAlarmFilter
{
    /// <summary>Gets the lowest priority, 1 to 1000.</summary>
    public int MinPriority { get; init; } = 1;

    /// <summary>Gets the highest priority.</summary>
    public int MaxPriority { get; init; } = 1_000;

    /// <summary>Gets the only rules whose alarms are sent; <see langword="null"/> for all.</summary>
    public IReadOnlyList<Guid>? OnlyRules { get; init; }

    /// <summary>Gets the rules whose alarms are not sent.</summary>
    public IReadOnlyList<Guid> ExceptRules { get; init; } = [];
}

/// <summary>Which events a child sends. A name is an event (<c>accessEvents.denied</c>) or all of a group (<c>armable.*</c>).</summary>
public sealed record FederationEventFilter
{
    /// <summary>Gets the only events that are sent; <see langword="null"/> for all.</summary>
    public IReadOnlyList<string>? Only { get; init; }

    /// <summary>Gets the events that are not sent.</summary>
    public IReadOnlyList<string> Except { get; init; } = [];

    /// <summary>Gets the lowest severity.</summary>
    public Severity MinSeverity { get; init; } = Severity.Unknown;
}

/// <summary>Which states of devices a child sends. The overall state and the connectivity always go along.</summary>
public sealed record FederationStateFilter
{
    /// <summary>Gets the properties, named as the events of <see cref="FederationEventFilter"/>.</summary>
    public IReadOnlyList<string> Properties { get; init; } = [];
}
