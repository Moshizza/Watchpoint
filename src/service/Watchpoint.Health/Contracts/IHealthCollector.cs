using Watchpoint.Kernel.Text;

namespace Watchpoint.Health.Contracts;

/// <summary>A raw measurement of a metric, before thresholds are applied.</summary>
/// <param name="Metric">The metric key, also the key of its threshold rule.</param>
/// <param name="Value">The value.</param>
/// <param name="Unit">The unit, or null.</param>
/// <param name="Warning">
/// A warning threshold that depends on the configuration (e.g. <c>log.effectiveRetention</c> warns below <c>Log:Retention</c>);
/// used when no rule names the metric's threshold. Null for metrics with static defaults.
/// </param>
/// <param name="Error">The configuration-dependent error threshold, as <paramref name="Warning"/>.</param>
public sealed record MetricReading(string Metric, decimal Value, string? Unit, decimal? Warning = null, decimal? Error = null);

/// <summary>What a collector measured for one item, before thresholds and hysteresis.</summary>
/// <param name="ItemId">The stable item id.</param>
/// <param name="Category">One of <see cref="HealthCategories"/>.</param>
/// <param name="Label">The translatable label.</param>
/// <param name="Metrics">The raw metrics.</param>
/// <param name="State">
/// A status the item reports by itself, independent of thresholds (a Faulted connection is an error, a licence in grace a
/// warning); null when only the thresholds decide.
/// </param>
/// <param name="Message">A translatable explanation of <paramref name="State"/>, or null.</param>
/// <param name="HelpKey">The documentation key, or null.</param>
/// <param name="Scope">Whose item it is, or null for the scope of its collector.</param>
/// <param name="Undecided">
/// Whether <paramref name="State"/> is shown but neither raises nor ends a fault: a connection that is starting is no fault,
/// and does not show either that the last one is over.
/// </param>
public sealed record HealthReading(
    string ItemId,
    string Category,
    Message Label,
    IReadOnlyList<MetricReading> Metrics,
    HealthStatus? State = null,
    Message? Message = null,
    string? HelpKey = null,
    HealthScope? Scope = null,
    bool Undecided = false);

/// <summary>Whose items a collector measures (spec HLT §5): it decides which node raises their system events.</summary>
public enum HealthScope
{
    /// <summary>Items that this node alone reports (its resources, the passes it runs): it raises their events.</summary>
    Node,

    /// <summary>Items that every node measures alike (database, licence): one node of the cluster raises their events.</summary>
    Site,

    /// <summary>
    /// Items of work that runs on one node at a time and moves between them (a connection, the session of a remote
    /// host): each node measures what it sees of them, one node of the cluster raises their events from what every node sends.
    /// </summary>
    Roaming,
}

/// <summary>Measures one area of the node or the site every snapshot (spec HLT §5).</summary>
public interface IHealthCollector
{
    /// <summary>Gets the collector name, used in logs when it fails.</summary>
    string Name { get; }

    /// <summary>Gets the category of the items it produces; a failure turns them <see cref="HealthStatus.Unknown"/>.</summary>
    string Category { get; }

    /// <summary>
    /// Gets whose items it produces. <see cref="HealthScope.Site"/> only when every node reports the same items: the events of
    /// a site item that the reporting node does not see are not raised.
    /// </summary>
    HealthScope Scope => HealthScope.Node;

    /// <summary>Measures now.</summary>
    /// <param name="at">The snapshot time.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The readings; empty when the area has nothing to report (e.g. no connection).</returns>
    ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct);
}
