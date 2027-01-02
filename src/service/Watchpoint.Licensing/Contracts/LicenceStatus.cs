using Watchpoint.Licensing.Format;

namespace Watchpoint.Licensing.Contracts;

/// <summary>The node's licensing state (spec LIC §10).</summary>
public enum LicenceState
{
    /// <summary>Running on the automatic trial (no licence imported yet).</summary>
    Trial,

    /// <summary>A valid licence is active and within all quotas.</summary>
    Licensed,

    /// <summary>One or more issues are within their grace period; supervision and most features still work.</summary>
    Grace,

    /// <summary>At least one issue's grace period has elapsed (spec LIC §10: CFG publish, old history, new connections blocked).</summary>
    Restricted,

    /// <summary>No licence and no (or expired) trial.</summary>
    Unlicensed,

    /// <summary>Not evaluated yet and nothing stored from before: nothing is restricted.</summary>
    Unknown,
}

/// <summary>The kind of a <see cref="LicenceIssue"/> (spec LIC §10).</summary>
public enum LicenceIssueKind
{
    /// <summary>More seats, mobile users or remote hosts are in use than the licence has. It restricts nothing: they are limited where somebody signs in or a host is paired.</summary>
    QuotaExceeded,

    /// <summary>Device units exceed their quota without a configuration change (e.g. failover, re-enabled devices on import).</summary>
    TemporaryOveruse,

    /// <summary>The running version was released after the licence's <c>supportUntil</c> date.</summary>
    SupportExpired,

    /// <summary>A subscription's term, or a trial/demo period, has ended.</summary>
    TermExpired,

    /// <summary>An online-validated licence has not checked in for too long.</summary>
    OnlineValidationOverdue,

    /// <summary>The local node's footprint does not match any licensed node closely enough.</summary>
    FootprintMismatch,

    /// <summary>A cluster member node has no licensed slot (spec LIC §10, M9).</summary>
    NodeNotLicensed,

    /// <summary>No licence and no valid trial.</summary>
    Missing,

    /// <summary>The licence document or the clock guard failed integrity checks.</summary>
    Tampered,

    /// <summary>The system clock of the node is behind the time of the licence; it restricts nothing.</summary>
    ClockRollback,

    /// <summary>A package or option in use is not included in the licence; it restricts nothing.</summary>
    FeatureMissing,

    /// <summary>The automatic trial, or an imported trial or demo licence, ends within seven days.</summary>
    TrialEnding,

    /// <summary>
    /// The stored licence was signed with a key, or written in a format, that this build does not know: update the
    /// product or import a current licence.
    /// </summary>
    Unverifiable,

    /// <summary>The system clock of the node went forward; it counts for the licence after it has held for a day. It restricts nothing.</summary>
    ClockAhead,

    /// <summary>What the site kept about its licence is gone or cannot be checked, and nothing else shows it.</summary>
    RecordsLost,

    /// <summary>The database holds no licence, or another one than the last that this site accepted.</summary>
    LicenceOutdated,

    /// <summary>The licence cannot be evaluated, for example because the database does not answer.</summary>
    StateUnknown,

    /// <summary>The devices of the database and those a node has in memory do not come to the same use.</summary>
    CountsDiffer,

    /// <summary>The same licence is used by another machine or installation.</summary>
    LicenceCopied,

    /// <summary>The term of the licence ends within thirty days; it restricts nothing.</summary>
    TermEnding,

    /// <summary>A licence for this hardware was issued for another installation; it restricts nothing.</summary>
    OtherInstallation,

    /// <summary>One client is signed in from two addresses at the same time; it restricts nothing.</summary>
    ClientAtTwoAddresses,
}

/// <summary>One active issue of the current <see cref="LicenceStatus"/> (spec LIC §10).</summary>
/// <param name="Kind">The issue kind.</param>
/// <param name="Since">When the issue first appeared.</param>
/// <param name="GraceUntil">When the grace period ends, or <see langword="null"/> when the kind has no grace.</param>
/// <param name="Details">Extra details for the banner/UI (e.g. node id, matched count, quota numbers).</param>
public sealed record LicenceIssue(LicenceIssueKind Kind, DateTimeOffset Since, DateTimeOffset? GraceUntil, IReadOnlyDictionary<string, object?> Details)
{
    /// <summary>
    /// Gets whether the grace period has ended. It stays so until the cause is repaired or a newly issued licence is imported, whatever the
    /// clock says (spec LIC §10).
    /// </summary>
    public bool Ended { get; init; }
}

/// <summary>Summary of the currently active licence, for display and status (spec LIC §10, §11).</summary>
/// <param name="LicenceId">The licence id.</param>
/// <param name="Version">The licence version.</param>
/// <param name="Edition">The edition name.</param>
/// <param name="ModelKind">The commercial model kind.</param>
/// <param name="ValidUntil">The model's relevant end date (term end / expiry), or <see langword="null"/> for perpetual.</param>
/// <param name="NodeMatches">Each licensed node's id and how many footprint components matched (out of 5).</param>
public sealed record LicenceSummary(
    string LicenceId,
    int Version,
    string Edition,
    LicenceModelKind ModelKind,
    DateTimeOffset? ValidUntil,
    IReadOnlyList<NodeFootprintMatch> NodeMatches)
{
    /// <summary>Gets a value indicating whether the licence checks in with the portal (spec LIC §9).</summary>
    public bool Online { get; init; }
}

/// <summary>One node's footprint match result, for the nodes table of the UI panel (spec LIC §11).</summary>
/// <param name="NodeId">The node id.</param>
/// <param name="MatchedCount">The number of matched components (0-5).</param>
/// <param name="ChipKey">Whether this node has the key in its chip that the licence names, or <see langword="null"/> when it names none (spec LIC §5.4).</param>
public sealed record NodeFootprintMatch(string NodeId, int MatchedCount, bool? ChipKey);

/// <summary>The node's full licensing status (spec LIC §10), cached by <see cref="ILicenceGate"/>.</summary>
/// <param name="State">The overall state.</param>
/// <param name="Issues">The currently active issues.</param>
/// <param name="Licence">The active licence's summary, or <see langword="null"/> when none (trial or unlicensed).</param>
/// <param name="Usage">The current usage snapshot.</param>
/// <param name="EvaluatedAt">When this status was computed.</param>
public sealed record LicenceStatus(LicenceState State, IReadOnlyList<LicenceIssue> Issues, LicenceSummary? Licence, Usage Usage, DateTimeOffset EvaluatedAt)
{
    /// <summary>
    /// Gets whether an announced end is told to everybody who is signed in: in its last seven days. Before, only who holds
    /// <c>config.licence</c> is told (spec LIC §11).
    /// </summary>
    public bool EndIsForEverybody => Licence?.ValidUntil is not { } end || end - EvaluatedAt <= TimeSpan.FromDays(7);
}
