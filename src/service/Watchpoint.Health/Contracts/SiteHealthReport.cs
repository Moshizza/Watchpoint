namespace Watchpoint.Health.Contracts;

/// <summary>
/// What was reported about the site-wide items (spec HLT §6): the node that reports them sends it with its snapshots and the
/// others pass it on, so that the next reporting node continues where it stopped.
/// </summary>
/// <param name="Chain">Identifies a line of reports: a node that knows no earlier report starts a new one.</param>
/// <param name="Revision">Increases with every snapshot of the reporting node; the highest is the latest.</param>
/// <param name="At">The reporting node's snapshot time: every change it saw until then is in <paramref name="Levels"/>.</param>
/// <param name="Levels">The reported statuses; a metric that never left <see cref="HealthStatus.Ok"/> is absent.</param>
/// <param name="Pending">The events decided but not known to be in the event log, oldest first.</param>
public sealed record SiteHealthReport(Guid Chain, long Revision, DateTimeOffset At, IReadOnlyList<SiteHealthLevel> Levels, IReadOnlyList<SiteHealthEvent> Pending);

/// <summary>The status last reported for a metric of a site-wide item.</summary>
/// <param name="ItemId">The item id.</param>
/// <param name="Metric">The metric key, or <c>state</c> for the state the item reports.</param>
/// <param name="Status">The reported status.</param>
/// <param name="Events">How many events were raised for it in this chain; part of their ids.</param>
/// <param name="Roaming">Whether it is an item of <see cref="HealthScope.Roaming"/>, whose fault also ends when no node has it any more.</param>
public sealed record SiteHealthLevel(string ItemId, string Metric, HealthStatus Status, int Events, bool Roaming = false);

/// <summary>A system event of a site-wide item.</summary>
/// <param name="Id">The record id in the event log; the same on every node, so that an event sent twice is stored once.</param>
/// <param name="ItemId">The item id.</param>
/// <param name="Metric">The metric key, or <c>state</c> for the state the item reports.</param>
/// <param name="Value">The value at the change (0 for a state).</param>
/// <param name="From">The status reported before.</param>
/// <param name="To">The new status.</param>
/// <param name="Threshold">The threshold crossed, or null.</param>
/// <param name="Unit">The metric unit, or null.</param>
/// <param name="At">When the change was seen.</param>
public sealed record SiteHealthEvent(
    Guid Id, string ItemId, string Metric, decimal Value, HealthStatus From, HealthStatus To, decimal? Threshold, string? Unit, DateTimeOffset At);
