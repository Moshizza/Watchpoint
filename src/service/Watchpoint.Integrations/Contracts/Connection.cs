using System.Text.Json;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Integrations.Contracts;

/// <summary>A configured connector instance (spec IRT §7.1). Secrets are referenced by vault id, never held in clear.</summary>
/// <param name="Id">The connection id.</param>
/// <param name="Name">The display name.</param>
/// <param name="PackageId">The package that provides the connector.</param>
/// <param name="PackageVersion">The package version the connection is pinned to.</param>
/// <param name="ServerType">The connector's server type in the package.</param>
/// <param name="Settings">The settings document, valid against the connector's settings schema.</param>
/// <param name="Secrets">The secret fields that are set: field id → vault secret id.</param>
/// <param name="LocationId">The default location of the connection's servers and devices.</param>
/// <param name="HostMode">Where the connector runs.</param>
/// <param name="HostId">The isolated or remote host, if any (M4).</param>
/// <param name="Enabled">Whether the connection should run.</param>
/// <param name="AutoImport">Whether newly discovered devices are imported automatically.</param>
/// <param name="DescribeInterval">How often the inventory is described and reconciled while connected.</param>
/// <param name="ProtocolTraceUntil">Protocol trace logging is enabled until this time.</param>
/// <param name="Version">The row version (optimistic concurrency).</param>
public sealed record Connection(ConnectionId Id, LocalizedName Name, PackageId PackageId, SemVersion PackageVersion,
    string ServerType, JsonElement Settings, IReadOnlyDictionary<string, SecretId> Secrets, LocationId LocationId,
    HostMode HostMode, HostId? HostId, bool Enabled, bool AutoImport, TimeSpan DescribeInterval,
    DateTimeOffset? ProtocolTraceUntil, long Version)
{
    /// <summary>The default <see cref="DescribeInterval"/>.</summary>
    public static readonly TimeSpan DefaultDescribeInterval = TimeSpan.FromHours(1);
}

/// <summary>Where a connector runs.</summary>
public enum HostMode
{
    /// <summary>In the node process, in the package's load context.</summary>
    InProcess,

    /// <summary>In an isolated integration host process on the node (IHO, M4).</summary>
    Isolated,

    /// <summary>In a remote integration host (IHO, M4).</summary>
    Remote,
}

/// <summary>The state of a connection (spec IRT §7.2).</summary>
public enum ConnectionState
{
    /// <summary>Enabled but not running (before the <c>Connections</c> start-up phase, after a stop for a restart, or its package is disabled).</summary>
    Configured,

    /// <summary>Not enabled.</summary>
    Disabled,

    /// <summary>The connector instance is being created, initialised and started, and has not reported connected yet.</summary>
    Starting,

    /// <summary>The connector reported connected.</summary>
    Connected,

    /// <summary>The connector reported degraded.</summary>
    Degraded,

    /// <summary>The connector lost its connection and reconnects by itself.</summary>
    Reconnecting,

    /// <summary>The connector failed (restarted with back-off), its initialisation was refused, or it has been reconnecting for too long.</summary>
    Faulted,

    /// <summary>The connector instance is being stopped and disposed.</summary>
    Stopping,
}

/// <summary>The live status of a connection.</summary>
/// <param name="Id">The connection.</param>
/// <param name="State">The state.</param>
/// <param name="Reason">Why the connection is in this state (connector messages are qualified with <c>packages.&lt;packageId&gt;.</c>, runtime reasons are <c>irt.connection.*</c>).</param>
/// <param name="Since">When the state was entered.</param>
/// <param name="RestartCount">How many times the runtime restarted the connector after a fault.</param>
/// <param name="LastConnectedAt">When the connector last reported connected.</param>
/// <param name="Counters">The counters since the node started.</param>
public sealed record ConnectionStatus(ConnectionId Id, ConnectionState State, Message? Reason,
    DateTimeOffset Since, int RestartCount, DateTimeOffset? LastConnectedAt, ConnectionCounters Counters)
{
    /// <summary>Gets the newest active package version above the connection's that serves its server type; <see langword="null"/> when there is none (IRT §11).</summary>
    public SemVersion? UpdateAvailable { get; init; }

    /// <summary>Gets a value indicating whether a package upgrade of the connection is under way (IRT §11): a pause is not a fault.</summary>
    public bool Upgrading { get; init; }

    /// <summary>Gets a value indicating whether the connection is being deleted (IRT §7.1): it takes seconds with many devices.</summary>
    public bool Deleting { get; init; }

    /// <summary>Gets the inventory work under way, the last failure and what was left out (IRT §7.4); <see langword="null"/> when nothing runs and the last one succeeded with nothing refused.</summary>
    public ConnectionInventory? Inventory { get; init; }

    /// <summary>Gets the reports lost since the node started because they came faster than it takes them (IRT §8); <see langword="null"/> when there are none.</summary>
    public ConnectionLosses? Losses { get; init; }

    /// <summary>
    /// Gets a value indicating whether the ingest slows the connection down because it sends too much (PIP §8), on the node that runs it. As the counters, it is
    /// what <see cref="IConnectionManager.GetStatus"/> finds now, not a part of a change of state.
    /// </summary>
    public bool Flooding { get; init; }

    /// <summary>
    /// Gets a value indicating whether the connection is connected but nothing came from its connector for longer than its limit (IRT §7.3), on the node that
    /// runs it; found now, as <see cref="Flooding"/>.
    /// </summary>
    public bool Silent { get; init; }
}

/// <summary>Reports of a connection that were lost, on the node that runs it.</summary>
/// <param name="Count">How many since the node started.</param>
/// <param name="LastAt">When the last one was lost.</param>
public sealed record ConnectionLosses(long Count, DateTimeOffset LastAt);

/// <summary>What the inventory of a connection does, on the node that runs it (IRT §7.4).</summary>
/// <param name="Run">What runs now, if anything.</param>
/// <param name="Failure">Why the last one failed; it stays until one succeeds, also while the next one runs.</param>
public sealed record ConnectionInventory(InventoryRun? Run, InventoryFailure? Failure)
{
    /// <summary>Gets what the registry refused; it stays until an inventory is taken over with nothing refused.</summary>
    public InventoryLeftOut? LeftOut { get; init; }
}

/// <summary>An inventory that is being read or taken over.</summary>
/// <param name="Since">When it began.</param>
/// <param name="Progress">How far it is; <see langword="null"/> while the connector still reads it.</param>
public sealed record InventoryRun(DateTimeOffset Since, InventoryProgress? Progress);

/// <summary>An inventory that was not taken over, or only in part.</summary>
/// <param name="At">When it failed.</param>
/// <param name="Reason">Why: <c>errors.&lt;code&gt;</c> with the arguments of the error.</param>
public sealed record InventoryFailure(DateTimeOffset At, Message Reason);

/// <summary>The counters of a connection since the node started.</summary>
/// <param name="ObservationsAccepted">Observations accepted, unchanged or coalesced by the ingest.</param>
/// <param name="ObservationsRejected">Observations rejected by the ingest or refused by the sink.</param>
/// <param name="UnknownDevices">Reports dropped because the device or server is not imported.</param>
/// <param name="CommandsSucceeded">Commands that succeeded.</param>
/// <param name="CommandsFailed">Commands that failed or were not supported.</param>
/// <param name="CommandLatencyP95Ms">The 95th percentile of the last 100 command durations, in milliseconds.</param>
/// <param name="SourceTimesBack">Property values whose source time was before that of the value reported before them (IRT §8.2).</param>
public sealed record ConnectionCounters(long ObservationsAccepted, long ObservationsRejected,
    long UnknownDevices, long CommandsSucceeded, long CommandsFailed, double CommandLatencyP95Ms, long SourceTimesBack)
{
    /// <summary>All counters at zero.</summary>
    public static ConnectionCounters Zero { get; } = new(0, 0, 0, 0, 0, 0, 0);
}

/// <summary>A state change of a connection.</summary>
/// <param name="previous">The previous state.</param>
/// <param name="status">The new status.</param>
public sealed class ConnectionStatusChangedEventArgs(ConnectionState previous, ConnectionStatus status) : EventArgs
{
    /// <summary>Gets the previous state.</summary>
    public ConnectionState Previous { get; } = previous;

    /// <summary>Gets the new status.</summary>
    public ConnectionStatus Status { get; } = status;
}

/// <summary>A request to create a connection.</summary>
/// <param name="Name">The display name.</param>
/// <param name="PackageId">The package.</param>
/// <param name="PackageVersion">The package version; <see langword="null"/> takes the latest active one.</param>
/// <param name="ServerType">The connector's server type.</param>
/// <param name="Settings">The settings document.</param>
/// <param name="SecretValues">The secret values by field id, stored in the vault (never persisted in clear).</param>
/// <param name="LocationId">The default location.</param>
/// <param name="AutoImport">Whether discovered devices are imported automatically.</param>
/// <param name="StartNow">Whether the connection is enabled (it starts now when the runtime is running).</param>
public sealed record NewConnection(LocalizedName Name, PackageId PackageId, SemVersion? PackageVersion,
    string ServerType, JsonElement Settings, IReadOnlyDictionary<string, string> SecretValues,
    LocationId LocationId, bool AutoImport, bool StartNow)
{
    /// <summary>
    /// Gets where the connector runs; <see langword="null"/>: the package's default (IHO §4: isolated for packages that recommend
    /// or require isolation and for development-signed packages, when isolated hosts are available; else in-process).
    /// </summary>
    public HostMode? HostMode { get; init; }

    /// <summary>Gets the remote host the connector runs on; required (and only allowed) with <see cref="Contracts.HostMode.Remote"/> (IHO §9).</summary>
    public HostId? HostId { get; init; }
}

/// <summary>A change to a connection; <see langword="null"/> members are kept.</summary>
/// <param name="Name">A new name.</param>
/// <param name="Settings">New settings (the whole document).</param>
/// <param name="SecretValues">Secrets to replace (field id → value; an empty value clears an optional field).</param>
/// <param name="LocationId">A new default location.</param>
/// <param name="Enabled">Start or stop the connection.</param>
/// <param name="AutoImport">A new auto-import flag.</param>
/// <param name="HostMode">A new host mode.</param>
/// <param name="DescribeInterval">A new describe interval.</param>
public sealed record ConnectionUpdate(LocalizedName? Name = null, JsonElement? Settings = null,
    IReadOnlyDictionary<string, string>? SecretValues = null, LocationId? LocationId = null, bool? Enabled = null,
    bool? AutoImport = null, HostMode? HostMode = null, TimeSpan? DescribeInterval = null)
{
    /// <summary>Gets the remote host to run on (with host mode <c>Remote</c>, IHO §9); a host mode other than <c>Remote</c> clears it.</summary>
    public HostId? HostId { get; init; }

    /// <summary>Gets a value indicating whether the update needs a running connector to restart.</summary>
    public bool NeedsRestart => Settings is not null || SecretValues is not null || HostMode is not null || HostId is not null;
}

/// <summary>A connection test with unsaved settings (the wizard): the secrets are used for the test only.</summary>
/// <param name="PackageId">The package.</param>
/// <param name="PackageVersion">The package version; <see langword="null"/> takes the latest active one.</param>
/// <param name="ServerType">The connector's server type.</param>
/// <param name="Settings">The settings document.</param>
/// <param name="SecretValues">The secret values by field id.</param>
/// <param name="ExistingConnection">An existing connection whose stored secrets fill the fields not given.</param>
public sealed record TestConnectionRequest(PackageId PackageId, SemVersion? PackageVersion, string ServerType,
    JsonElement Settings, IReadOnlyDictionary<string, string> SecretValues, ConnectionId? ExistingConnection = null);

/// <summary>A state change of a connection as recorded in its timeline (<c>connection_events</c>).</summary>
/// <param name="ConnectionId">The connection.</param>
/// <param name="At">When the state was entered.</param>
/// <param name="State">The state.</param>
/// <param name="Reason">Why, if known.</param>
public sealed record ConnectionEvent(ConnectionId ConnectionId, DateTimeOffset At, ConnectionState State, Message? Reason);
