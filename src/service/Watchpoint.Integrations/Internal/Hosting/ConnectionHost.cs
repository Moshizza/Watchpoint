using Watchpoint.Integration.Abstractions;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Internal.Packages;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Integrations.Loading;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Integrations.Internal.Hosting;

/// <summary>A connector instance created by a host, with what keeps its code loaded.</summary>
/// <param name="Connector">The instance.</param>
/// <param name="Permissions">The permissions the manifest grants the connector (e.g. <c>inboundTcp</c>).</param>
/// <param name="Release">Releases the code (the package load context lease); called once the instance is disposed or abandoned.</param>
internal sealed record HostedConnector(IConnector Connector, IReadOnlySet<string> Permissions, IDisposable? Release)
{
    /// <summary>Gets the limits the manifest declares for the connector.</summary>
    public Watchpoint.Model.Documents.ConnectorLimitsDoc? Limits { get; init; }
}

/// <summary>
/// Where connector instances run (spec IRT §3). M1 has the in-process host; IHO (M4) adds isolated and remote hosts
/// behind this abstraction.
/// </summary>
internal interface IConnectionHost
{
    HostMode Mode { get; }

    /// <summary>As <see cref="Create(Connection)"/>, in a process of its own where the host can (isolated).</summary>
    Result<HostedConnector> Create(Connection connection, bool ownProcess) => Create(connection);

    /// <summary>Gets whether connections of <paramref name="mode"/> can run here.</summary>
    bool Supports(HostMode mode) => mode == Mode;

    /// <summary>Creates a new connector instance of the connection's package version and server type.</summary>
    Result<HostedConnector> Create(Connection connection);

    /// <summary>Why a connection of <paramref name="mode"/> cannot be placed on <paramref name="hostId"/>, if it cannot (IHO §9).</summary>
    Error? CheckPlacement(HostMode mode, HostId? hostId) => null;

    /// <summary>The connection was restarted or started by hand: a failover is forgotten (IHO §9, no automatic move back).</summary>
    void Forget(ConnectionId id)
    {
    }

    /// <summary>
    /// How long until the connection, started again, would move to its backup host (zero: now); <see langword="null"/> when it
    /// would not (IHO §9): its host is connected, it has no connected backup, or it already moved.
    /// </summary>
    TimeSpan? FailoverDue(Connection connection) => null;

    /// <summary>The connected host the connection would start on now, if it is one that connects by itself (a remote host).</summary>
    HostId? ReadyHost(Connection connection) => null;

    /// <summary>A host connected, went away or changed its settings: <see cref="FailoverDue"/> may differ. Handlers must not block.</summary>
    event Action<HostInfo>? HostChanged
    {
        add { }
        remove { }
    }
}

/// <summary>Runs connectors in the node process, in their package's load context (ADR-003: types are isolated, faults are not).</summary>
internal sealed class InProcessHost(PackageCatalog catalog, PackageLoadContextPool pool) : IConnectionHost
{
    public HostMode Mode => HostMode.InProcess;

    /// <summary>The permissions a manifest grants its connectors: exactly those it declares (<c>inboundTcp</c>, <c>inboundUdp</c>).</summary>
    /// <param name="manifest">The manifest.</param>
    /// <returns>The permissions.</returns>
    internal static IReadOnlySet<string> PermissionsOf(Watchpoint.Model.Documents.ManifestDocument manifest) =>
        new HashSet<string>(manifest.Permissions ?? [], StringComparer.Ordinal);

    public Result<HostedConnector> Create(Connection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (!catalog.GetLoadable(connection.PackageId, connection.PackageVersion).TryGetValue(out var loadable, out var error))
        {
            return error;
        }

        var (packageDir, manifest) = loadable;
        var definition = manifest.Connectors.FirstOrDefault(c => c.ServerType == connection.ServerType);
        if (definition is null)
        {
            return IntegrationErrors.NotFound(connection.PackageId, connection.PackageVersion.ToString()).WithArg("serverType", connection.ServerType);
        }

        var lease = pool.Acquire(connection.PackageId, connection.PackageVersion, packageDir, ConnectorClass.Split(definition.Class).Assembly);
        try
        {
            // The permissions are those the manifest declares (inboundTcp, inboundUdp); a package that declares none is granted none.
            return new HostedConnector(lease.CreateConnector(definition.Class), PermissionsOf(manifest), lease) { Limits = definition.Limits };
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }
}

/// <summary>
/// Runs connectors in an isolated host process of their group (IHO §6): the instance is a proxy from
/// <see cref="IIsolatedHosts"/>; the host process loads the package itself (from the same verified copy).
/// </summary>
internal sealed class IsolatedHost(PackageCatalog catalog, IIsolatedHosts hosts) : IConnectionHost
{
    public HostMode Mode => HostMode.Isolated;

    public Result<HostedConnector> Create(Connection connection) => Create(connection, ownProcess: false);

    public Result<HostedConnector> Create(Connection connection, bool ownProcess)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return SpecOf(catalog, connection).TryGetValue(out var specOf, out var error)
            ? new HostedConnector(hosts.CreateConnector(specOf.Spec with { OwnProcess = ownProcess }), specOf.Spec.Permissions, null) { Limits = specOf.Limits }
            : error;
    }

    /// <summary>The spec of a connection's connector for a host process (isolated or remote), with its manifest's limits.</summary>
    internal static Result<(IsolatedConnectorSpec Spec, Watchpoint.Model.Documents.ConnectorLimitsDoc? Limits)> SpecOf(PackageCatalog catalog, Connection connection)
    {
        if (!catalog.GetLoadable(connection.PackageId, connection.PackageVersion).TryGetValue(out var loadable, out var error))
        {
            return error;
        }

        var (packageDir, manifest) = loadable;
        var definition = manifest.Connectors.FirstOrDefault(c => c.ServerType == connection.ServerType);
        if (definition is null)
        {
            return IntegrationErrors.NotFound(connection.PackageId, connection.PackageVersion.ToString()).WithArg("serverType", connection.ServerType);
        }

        if (!catalog.GetSettingsSchema(connection.PackageId, connection.PackageVersion, connection.ServerType).TryGetValue(out var schema, out error))
        {
            return error;
        }

        var spec = new IsolatedConnectorSpec(connection.Id.Value, connection.PackageId.Value, connection.PackageVersion.ToString(), packageDir, definition.Class,
            connection.Settings, [.. schema.Secrets.Select(s => s.Id)], InProcessHost.PermissionsOf(manifest))
        {
            SecretPatterns = [.. schema.Secrets.Where(s => s.Pattern).Select(s => s.Id)],
            ProtocolTraceUntil = connection.ProtocolTraceUntil,
            Limits = HostResourceLimits.From(definition.Limits?.MemoryLimitMb, definition.Limits?.CpuWeight),
            HostArchitecture = manifest.HostArchitecture ?? IsolationGroups.AnyArchitecture,
        };
        return (spec, definition.Limits);
    }
}

/// <summary>
/// Runs connectors on remote hosts (IHO §9): the connection names its host; the proxy comes from <see cref="IRemoteHosts"/> and
/// the host fetches the package by its manifest hash. When the host has been unavailable for <see cref="HostingOptions.FailoverDelay"/>
/// and has a backup host, the connection starts on the backup, and stays there until it is restarted, started or changed by hand.
/// </summary>
internal sealed class RemoteConnectionHost(PackageCatalog catalog, IRemoteHosts hosts, HostRegistry registry, HostingOptions options, TimeProvider time,
    Microsoft.Extensions.Logging.ILogger logger) : IConnectionHost
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ConnectionId, (Guid Primary, Guid Backup)> _failedOver = new();

    public event Action<HostInfo>? HostChanged
    {
        add => registry.Changed += value;
        remove => registry.Changed -= value;
    }

    public HostMode Mode => HostMode.Remote;

    public Error? CheckPlacement(HostMode mode, HostId? hostId)
    {
        if (mode != HostMode.Remote)
        {
            return null;
        }

        return hostId is { } host && registry.Credential(host.Value) is not null
            ? null
            : CommonErrors.ValidationFailed([FieldError.Create("/hostId", ErrorCode.FromTrusted(HostingErrors.HostNotFound), ("host", hostId?.Value.ToString("D")))]);
    }

    public void Forget(ConnectionId id) => _failedOver.TryRemove(id, out _);

    /// <summary>The host the connection runs on now: its failover host once it moved, else its own (the backup after the delay).</summary>
    public Guid? Placement(Connection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (MovedTo(connection) is { } moved)
        {
            return moved;
        }

        if (Candidate(connection) is { } candidate && Remaining(candidate.Since) == TimeSpan.Zero)
        {
            _failedOver[connection.Id] = (candidate.Primary, candidate.Backup);
            IntegrationLog.ConnectionFailedOver(logger, connection.Id.Value, candidate.Backup, candidate.Primary, candidate.Since);
            return candidate.Backup;
        }

        return connection.HostId?.Value;
    }

    public TimeSpan? FailoverDue(Connection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return connection.HostMode == HostMode.Remote && MovedTo(connection) is null && Candidate(connection) is { } candidate ? Remaining(candidate.Since) : null;
    }

    public HostId? ReadyHost(Connection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return connection.HostMode == HostMode.Remote && (MovedTo(connection) ?? connection.HostId?.Value) is { } id && hosts.Find(id) is { State: HostState.Ready }
            ? HostId.From(id)
            : null;
    }

    public Result<HostedConnector> Create(Connection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (Placement(connection) is not { } hostId)
        {
            return Error.NotFound(HostingErrors.HostNotFound, ("connection", connection.Id.Value.ToString("D")));
        }

        if (!IsolatedHost.SpecOf(catalog, connection).TryGetValue(out var specOf, out var error))
        {
            return error;
        }

        var manifest = Path.Combine(specOf.Spec.PackageDir, "manifest.json");
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(manifest)));
        var backup = registry.Get(HostId.From(hostId)).TryGetValue(out var info, out _) ? info.BackupHost?.Value : null;
        var spec = specOf.Spec with { PackageSha256 = sha, BackupHostId = backup };
        return new HostedConnector(hosts.CreateConnector(hostId, spec), spec.Permissions, null) { Limits = specOf.Limits };
    }

    /// <summary>The backup the connection moved to; a move away from another host than its present one no longer counts.</summary>
    private Guid? MovedTo(Connection connection) =>
        _failedOver.TryGetValue(connection.Id, out var moved) && moved.Primary == connection.HostId?.Value ? moved.Backup : null;

    /// <summary>
    /// The connected backup of a connection whose own host is unavailable, and since when it is. A host the node has not seen yet
    /// (it has just started, or the host was just paired) is not known to be down: the connection is placed on it, which creates
    /// it unavailable from then on, so the delay counts from there. The host is read once: read twice, it could connect in between.
    /// </summary>
    private (Guid Primary, Guid Backup, DateTimeOffset Since)? Candidate(Connection connection) =>
        connection.HostId is { } primary
            && hosts.Find(primary.Value) is { State: not HostState.Ready, UnavailableSince: { } since }
            && registry.Get(primary).TryGetValue(out var info, out _) && info.BackupHost is { } backup
            && hosts.Find(backup.Value) is { State: HostState.Ready }
            ? (primary.Value, backup.Value, since)
            : null;

    private TimeSpan Remaining(DateTimeOffset since) =>
        since + options.FailoverDelay - time.GetUtcNow() is { Ticks: > 0 } left ? left : TimeSpan.Zero;
}

/// <summary>Chooses the host of a connection from its <see cref="Connection.HostMode"/> (IHO §4); remote hosts arrive with T4.02.</summary>
internal sealed class ConnectionHostRouter(IEnumerable<IConnectionHost> hosts) : IConnectionHost
{
    private readonly IConnectionHost[] _hosts = [.. hosts];

    public HostMode Mode => HostMode.InProcess;

    public event Action<HostInfo>? HostChanged
    {
        add => Array.ForEach(_hosts, h => h.HostChanged += value);
        remove => Array.ForEach(_hosts, h => h.HostChanged -= value);
    }

    public bool Supports(HostMode mode) => Array.Exists(_hosts, h => h.Supports(mode));

    public TimeSpan? FailoverDue(Connection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return Array.Find(_hosts, h => h.Supports(connection.HostMode))?.FailoverDue(connection);
    }

    public HostId? ReadyHost(Connection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return Array.Find(_hosts, h => h.Supports(connection.HostMode))?.ReadyHost(connection);
    }

    public Result<HostedConnector> Create(Connection connection) => Create(connection, ownProcess: false);

    public Result<HostedConnector> Create(Connection connection, bool ownProcess)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return Array.Find(_hosts, h => h.Supports(connection.HostMode)) is { } host
            ? host.Create(connection, ownProcess)
            : IntegrationErrors.HostModeUnavailable(ConnectionColumns.HostModeText(connection.HostMode));
    }

    public Error? CheckPlacement(HostMode mode, HostId? hostId) =>
        mode == HostMode.Remote && hostId is null
            ? CommonErrors.ValidationFailed([FieldError.Create("/hostId", CommonErrorCodes.ValueRequired)])
            : mode != HostMode.Remote && hostId is not null
                ? CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt("/hostId", "absent unless hostMode is remote")])
                : Array.Find(_hosts, h => h.Supports(mode))?.CheckPlacement(mode, hostId);

    public void Forget(ConnectionId id)
    {
        foreach (var host in _hosts)
        {
            host.Forget(id);
        }
    }
}
