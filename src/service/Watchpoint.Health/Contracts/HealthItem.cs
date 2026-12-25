using Watchpoint.Kernel.Text;

namespace Watchpoint.Health.Contracts;

/// <summary>The health categories of the dashboard grid (spec HLT §4).</summary>
public static class HealthCategories
{
    /// <summary>Node resources and clock.</summary>
    public const string Node = "node";

    /// <summary>The database.</summary>
    public const string Database = "database";

    /// <summary>The event log (NATS JetStream).</summary>
    public const string EventLog = "eventLog";

    /// <summary>The ingest pipeline.</summary>
    public const string Pipeline = "pipeline";

    /// <summary>Connections and integration hosts.</summary>
    public const string Integrations = "integrations";

    /// <summary>Media gateways.</summary>
    public const string Video = "video";

    /// <summary>The script host.</summary>
    public const string Scripts = "scripts";

    /// <summary>File storage.</summary>
    public const string Files = "files";

    /// <summary>Certificates, audit chain, sign-ins.</summary>
    public const string Security = "security";

    /// <summary>Licence state and usage.</summary>
    public const string Licence = "licence";

    /// <summary>Backups.</summary>
    public const string Backups = "backups";

    /// <summary>Configured objects that cannot work as they are.</summary>
    public const string Configuration = "configuration";

    /// <summary>Messages to people (e-mail, SMS, webhooks).</summary>
    public const string Notifications = "notifications";
}

/// <summary>One measured value of a health item, with the thresholds in force (spec HLT §4).</summary>
/// <param name="Name">The metric key, also the key of its threshold rule (e.g. <c>node.cpu</c>).</param>
/// <param name="Value">The measured value.</param>
/// <param name="Unit">The unit (<c>%</c>, <c>ms</c>, <c>s</c>, <c>GB</c>, <c>records</c>…), or null.</param>
/// <param name="Warning">The warning threshold in force, or null.</param>
/// <param name="Error">The error threshold in force, or null.</param>
public sealed record HealthMetric(string Name, decimal Value, string? Unit, decimal? Warning, decimal? Error);

/// <summary>One line of the health dashboard: a node resource, a dependency, a connection… (spec HLT §4).</summary>
/// <param name="Id">The stable item id: <c>node.&lt;id&gt;.cpu</c>, <c>db.replication.lag</c>, <c>connection.&lt;id&gt;</c>…</param>
/// <param name="Category">One of <see cref="HealthCategories"/>.</param>
/// <param name="Label">The translatable label.</param>
/// <param name="Status">The status after thresholds and hysteresis.</param>
/// <param name="Metrics">The metrics.</param>
/// <param name="Message">A translatable explanation of a non-Ok status, or null.</param>
/// <param name="HelpKey">The documentation key of the item, or null.</param>
/// <param name="At">When it was measured.</param>
public sealed record HealthItem(
    string Id,
    string Category,
    Message Label,
    HealthStatus Status,
    IReadOnlyList<HealthMetric> Metrics,
    Message? Message,
    string? HelpKey,
    DateTimeOffset At);
