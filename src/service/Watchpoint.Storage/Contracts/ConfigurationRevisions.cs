using System.Data.Common;

namespace Watchpoint.Storage.Contracts;

/// <summary>A table whose content a module keeps in memory: any write raises the revision of <paramref name="Part"/> (spec STO §7.4).</summary>
/// <param name="Part">The part of the configuration that is read again (<see cref="ConfigurationParts"/>).</param>
/// <param name="Module">The module name of the storage registration, e.g. <c>Alarms</c> (schema <c>wp_alarms</c>).</param>
/// <param name="Table">The table.</param>
/// <param name="IgnoredColumns">Columns that do not count: an update of these alone (a sign-in) does not raise the revision.</param>
public sealed record RevisionedTable(string Part, string Module, string Table, IReadOnlyCollection<string> IgnoredColumns);

/// <summary>
/// The parts of the configuration that every node keeps in memory and reads again when another node changed them (spec STO §7.4). A part that is
/// published carries the name of the module in the object type catalogue (CFG §4).
/// </summary>
public static class ConfigurationParts
{
    /// <summary>Alarm rules, overrides, procedures and alarm settings.</summary>
    public const string Alarms = "Alarms";

    /// <summary>Calendars and holiday sets.</summary>
    public const string Scheduling = "Scheduling";

    /// <summary>Channels, templates, contacts, on-call rosters and subscriptions.</summary>
    public const string Notifications = "Notifications";

    /// <summary>What each user set for their own notifications: apart, so that no publish makes a user wait.</summary>
    public const string NotificationSettings = "NotificationSettings";

    /// <summary>History policies and retention.</summary>
    public const string History = "History";

    /// <summary>Health thresholds.</summary>
    public const string Health = "Health";

    /// <summary>Maintenance periods.</summary>
    public const string Maintenance = "Maintenance";

    /// <summary>The published automations.</summary>
    public const string Automations = "Automations";

    /// <summary>The published scripts.</summary>
    public const string Scripts = "Scripts";

    /// <summary>Report templates.</summary>
    public const string Reports = "Reports";

    /// <summary>The published plans: nothing of them is kept in memory, the open viewers are told (SYN §7.4).</summary>
    public const string Synoptics = "Synoptics";

    /// <summary>The links to other sites.</summary>
    public const string Federation = "Federation";

    /// <summary>The user accounts.</summary>
    public const string Identity = "Identity";

    /// <summary>
    /// Gets the tables that raise a revision. The one list: the trigger of every provider comes from it. Which tables are not in it, and why, is in
    /// spec STO §7.4 (checked by STO-I-020).
    /// </summary>
    public static IReadOnlyList<RevisionedTable> Tables { get; } =
    [
        new(Alarms, "Alarms", "rules", []),
        new(Alarms, "Alarms", "rule_overrides", []),
        new(Alarms, "Alarms", "procedures", []),
        new(Alarms, "Alarms", "settings", []),
        new(Scheduling, "Scheduling", "calendars", []),
        new(Scheduling, "Scheduling", "holiday_sets", []),
        new(Notifications, "Notifications", "channels", []),
        new(Notifications, "Notifications", "templates", []),
        new(Notifications, "Notifications", "contacts", []),
        new(Notifications, "Notifications", "rosters", []),
        new(Notifications, "Notifications", "subscriptions", []),
        new(NotificationSettings, "Notifications", "user_settings", []),
        new(History, "HistoryConfig", "policy_overrides", []),
        new(History, "HistoryConfig", "settings", []),
        new(Health, "Health", "settings", []),
        new(Automations, "Automations", "definitions", []),
        new(Scripts, "Scripting", "scripts", []),
        new(Scripts, "Scripting", "http_endpoints", []),
        new(Reports, "Reports", "templates", []),
        new(Synoptics, "Synoptics", "documents", []),

        new(Federation, "Federation", "links", []),

        // When a reminder was sent.
        new(Maintenance, "Maintenance", "periods", ["last_notice_at"]),

        // A sign-in writes the time of it, and the row version with it.
        new(Identity, "Identity", "users", ["last_sign_in_at", "row_version", "updated_at"]),
    ];
}

/// <summary>What a module keeps in memory of one part of the configuration; it is asked to read it again when another node changed it.</summary>
public interface IConfigurationPart
{
    /// <summary>Gets the part (<see cref="ConfigurationParts"/>).</summary>
    string Part { get; }

    /// <summary>
    /// Reads the part again from the database and puts it in force. When it fails, what was in force before stays. A write of this node that happens
    /// meanwhile must not be undone by what was read before it.
    /// </summary>
    /// <param name="ct">Cancelled after a time limit.</param>
    /// <returns>A task.</returns>
    Task ReloadAsync(CancellationToken ct);
}

/// <summary>
/// A part of the configuration whose module counts its own revision and follows the other nodes itself (spec STO §7.4): the registry. A publish asks it
/// the same questions as the parts of <see cref="ConfigurationParts"/>, and health shows it with them.
/// </summary>
public interface ISelfRevisionedPart
{
    /// <summary>Gets the part: the name of the module in the object type catalogue.</summary>
    string Part { get; }

    /// <summary>
    /// Gets the revision in force on this node. A write that a transaction of this node prepared brings in what others committed before it, and keeps
    /// everybody else out until the transaction ends.
    /// </summary>
    long Revision { get; }

    /// <summary>Gets whether this node could not compare with the database for 60 s.</summary>
    bool IsBehind { get; }

    /// <summary>Compares with the database and reads what others changed.</summary>
    /// <param name="ct">Cancelled after a time limit.</param>
    /// <returns>A task that fails when the database cannot be read.</returns>
    Task CatchUpAsync(CancellationToken ct);
}

/// <summary>The revision of a part as a transaction sees it.</summary>
/// <param name="Before">The revision before this transaction wrote.</param>
/// <param name="Current">The revision with the writes of this transaction.</param>
public readonly record struct PartRevision(long Before, long Current);

/// <summary>The revisions in the configuration database: <c>wp_config.module_revisions</c>, raised by the database itself (spec STO §7.4).</summary>
public interface IRevisionStore
{
    /// <summary>
    /// Creates what is missing: the table of the revisions and the trigger on every table of the list that exists. Under the migration lock, after the
    /// migrations of the modules. A trigger that is new or changed raises the revision.
    /// </summary>
    /// <param name="tables">The tables.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task InstallAsync(IReadOnlyCollection<RevisionedTable> tables, CancellationToken ct);

    /// <summary>Reads the committed revisions.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The revisions by part.</returns>
    Task<IReadOnlyDictionary<string, long>> ReadAsync(CancellationToken ct);

    /// <summary>Reads the revisions inside a transaction: a part it wrote is locked until it ends.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="transaction">Its transaction.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The revisions by part.</returns>
    Task<IReadOnlyDictionary<string, PartRevision>> ReadAsync(DbConnection connection, DbTransaction transaction, CancellationToken ct);
}

/// <summary>
/// Keeps what this node has in memory equal to what the nodes of the cluster wrote (spec STO §7.4, CFG §7.2). Alone (no cluster) it reads nothing and
/// refuses nothing.
/// </summary>
public interface IConfigurationRevisions
{
    /// <summary>Gets whether other nodes write the configuration too.</summary>
    bool HasOtherNodes { get; }

    /// <summary>Gets the parts this node could not bring up to date for 60 s: it goes on with their last good state.</summary>
    IReadOnlyList<string> Behind { get; }

    /// <summary>
    /// Lets the periodic comparison begin, once the modules have read their tables. The first one reads every part again: what another node wrote
    /// during the start-up may have been missed.
    /// </summary>
    void Start();

    /// <summary>
    /// Brings every part up to date and keeps the given ones as they are until the publish ends: nothing reads them again meanwhile. The others are
    /// brought up to date as far as possible.
    /// </summary>
    /// <param name="parts">The parts the publish touches (others are ignored).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The publish as the revisions see it; dispose it when the publish is over.</returns>
    /// <exception cref="ConfigurationNotCurrentException">One of the given parts could not be read.</exception>
    Task<IPublishRevisions> CatchUpAsync(IReadOnlyCollection<string> parts, CancellationToken ct);
}

/// <summary>A publish between the moment its node is up to date and its end.</summary>
public interface IPublishRevisions : IDisposable
{
    /// <summary>Whether nobody else wrote the parts since <see cref="IConfigurationRevisions.CatchUpAsync"/>. Asked last before the commit.</summary>
    /// <param name="connection">The connection of the publish.</param>
    /// <param name="transaction">Its transaction, in which every module wrote.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><see langword="false"/> when the publish must be checked again.</returns>
    Task<bool> AreCurrentAsync(DbConnection connection, DbTransaction transaction, CancellationToken ct);

    /// <summary>Whether somebody else wrote the parts since, outside of any transaction (after a refusal).</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns><see langword="true"/> when the refusal may come from what this node did not know.</returns>
    Task<bool> HaveMovedAsync(CancellationToken ct);

    /// <summary>The publish is committed and a module has its part in force: it need not be read again.</summary>
    /// <param name="part">The part.</param>
    void InForce(string part);
}

/// <summary>A part of the configuration that another node changed could not be read again.</summary>
/// <param name="part">The part.</param>
/// <param name="inner">Why.</param>
public sealed class ConfigurationNotCurrentException(string part, Exception? inner)
    : Exception($"The configuration of {part} changed on another node and could not be read again.", inner)
{
    /// <summary>Gets the part.</summary>
    public string Part { get; } = part;
}
