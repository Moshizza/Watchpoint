using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Internal.Context;
using Watchpoint.Integrations.Internal.Hosting;
using Watchpoint.Integrations.Internal.Packages;
using Watchpoint.Integrations.Internal.Ptz;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Integrations.Loading;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Integrations.Internal.Connections;

/// <summary>M1 admission: every connection is allowed (LIC adds the feature check in M7).</summary>
internal sealed class AllowAllConnectionAdmission : IConnectionAdmission
{
    public Result Admit(PackageInfo package, string serverType) => Result.Success();
}

/// <summary>Without a licence module every remote host is allowed.</summary>
internal sealed class AllowAllRemoteHostAdmission : IRemoteHostAdmission
{
    public Result Admit(int inUse) => Result.Success();
}

/// <summary>
/// The connection manager (spec IRT §7): configuration and secrets (serialised per connection, persisted with
/// optimistic concurrency), one <see cref="ConnectionRuntime"/> per connection, staggered activation at the
/// <c>Connections</c> start-up phase, the watchdog, and the hooks from the package catalogue, the registry and the ingest.
/// </summary>
internal sealed partial class ConnectionManager : IConnectionManager, IConnectionUpgrades, IUpgradeBatches, IConnectionTransactionalWriter, IConnectionsLifecycle, IConnectionCommandChannel, IPackageConnections, IIngestFloodingListener, IAsyncDisposable
{
    public const int MaxNameLength = 128;
    public static readonly TimeSpan MaxProtocolTrace = TimeSpan.FromHours(1);
    public static readonly TimeSpan EventRetention = TimeSpan.FromDays(30);

    private readonly ConcurrentDictionary<ConnectionId, ConnectionRuntime> _runtimes = new();
    private readonly ConcurrentDictionary<ConnectionId, SemaphoreSlim> _locks = new();
    private readonly IConnectionRepository _repository;
    private readonly IPackageCatalog _packages;
    private readonly IConnectionHost _host;
    private readonly ISecretVault _vault;
    private readonly IRegistryReader _registry;
    private readonly IRegistryTransactionalWriter _registryWriter;
    private readonly IRegistryCatchUp? _registryCatchUp;
    private readonly IConnectionAdmission _admission;
    private readonly ConnectorContextFactory _contexts;
    private readonly ConnectionRuntimeServices _services;
    private readonly ConnectionsOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private readonly List<ITimer> _staggerTimers = [];
    private readonly CancellationTokenSource _shutdown = new();
    private readonly IWorkOwnership _ownership;
    private readonly PtzLocks _ptz;
    private readonly IAuditSink? _audit;
    private readonly IntegrationAudit? _acts;
    private readonly Lock _ownershipGate = new();
    private readonly Dictionary<ConnectionId, long> _ownershipChanges = [];

    // The stop that the last loss of a connection began: a handover waits for it.
    private readonly ConcurrentDictionary<ConnectionId, Task> _givenUp = new();
    private readonly Lock _declareGate = new();
    private readonly CancellationTokenSource _following = new();
    private readonly ConcurrentDictionary<Task, byte> _takeovers = new();
    private ITimer? _watchdog;
    private ITimer? _refreshTimer;
    private Task _refresh = Task.CompletedTask;
    private bool _refreshFailed;
    private DateTimeOffset _lastPurge;
    private bool _loaded;
    private bool _activated;
    private int _disposed;

    public ConnectionManager(IConnectionRepository repository, IConnectionStoreRepository storeRepository, IPackageCatalog packages, IConnectionHost host,
        ISecretVault vault, IRegistryReader registry, IRegistryTransactionalWriter registryWriter, IConnectionAdmission admission, ConnectorContextFactory contexts,
        InventoryCoordinator inventory, ConnectionStateRecorder recorder, ConnectionsOptions options, TimeProvider time, ILogger<ConnectionManager> logger,
        Func<double>? random = null, IWorkOwnership? ownership = null, IAuditSink? audit = null, IUpgradePolicy? policy = null,
        IConnectionUpgradeRepository? upgrades = null, IUpgradeBatchRepository? batches = null, PtzOptions? ptz = null,
        IRegistryCatchUp? registryCatchUp = null, IntegrationAudit? acts = null)
    {
        _acts = acts;
        _ptz = new PtzLocks(time, (ptz ?? PtzOptions.Default).HoldTime, (connection, camera, error) => IntegrationLog.CameraNotStopped(logger, connection.Value, camera.NativeId, error));
        _upgrades = upgrades ?? repository as IConnectionUpgradeRepository;
        _batches = batches ?? repository as IUpgradeBatchRepository;
        _policy = policy;
        _storeRepository = storeRepository;
        _ownership = ownership ?? new SingleNodeWorkOwnership();
        _audit = audit;
        _repository = repository;
        _packages = packages;
        _host = host;
        _vault = vault;
        _registry = registry;
        _registryWriter = registryWriter;
        _registryCatchUp = registryCatchUp;
        _admission = admission;
        _contexts = contexts;
        _options = options;
        _time = time;
        _logger = logger;
        _services = new ConnectionRuntimeServices
        {
            Host = host,
            Packages = packages,
            Contexts = contexts,
            StoreRepository = storeRepository,
            Inventory = inventory,
            Recorder = recorder,
            Registry = registry,
            Options = options,
            Time = time,
            Logger = logger,
            Random = random ?? Random.Shared.NextDouble,
        };
        _services.TrialConnected = MarkConnectedAsync;
        _services.CursorGap = NoteCursorGapAsync;
        recorder.StatusChanged += (sender, args) => StatusChanged?.Invoke(this, args);
        packages.Changed += OnPackageChanged;
        registry.Changed += OnRegistryChanged;
        host.HostChanged += OnHostChanged;
        if (_ownership.IsClustered)
        {
            _ownership.Changed += OnOwnershipChanged;
            _ownership.OnHandover((work, ct) => !work.IsPartition && _givenUp.TryGetValue(work.Connection, out var stopped) ? stopped.WaitAsync(ct) : Task.CompletedTask);
        }
    }

    /// <summary>How long a publish waits for a change of a connection: longer than a connector takes to stop (15 s).</summary>
    internal static readonly TimeSpan PublishWait = TimeSpan.FromSeconds(30);

    public event EventHandler<ConnectionStatusChangedEventArgs>? StatusChanged;

    internal IEnumerable<ConnectionRuntime> Runtimes => _runtimes.Values;

    /// <summary>Gets the connections this node knows, whoever runs them.</summary>
    internal ICollection<ConnectionId> Known => _runtimes.Keys;

    internal ConnectionRuntime? Runtime(ConnectionId id) => _runtimes.TryGetValue(id, out var runtime) ? runtime : null;

    /// <summary>Loads the stored connections (start-up phase <c>Catalogue</c>, after the package scan); idempotent.</summary>
    public async Task LoadAsync(CancellationToken ct)
    {
        await _loadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_loaded)
            {
                return;
            }

            foreach (var connection in await _repository.ListAsync(ct).ConfigureAwait(false))
            {
                await AddAsync(connection).ConfigureAwait(false);
            }

            await LoadUpgradesAsync(ct).ConfigureAwait(false);
            Volatile.Write(ref _loaded, true);
            DeclareConnections();
        }
        finally
        {
            _loadGate.Release();
        }
    }

    /// <summary>
    /// Start-up phase <c>Connections</c>: enabled connections start one <c>Connections:StartStagger</c> apart (0, 200,
    /// 400 ms…), the watchdog starts. Returns once the starts are scheduled.
    /// </summary>
    public async Task ActivateAsync(CancellationToken ct)
    {
        await LoadAsync(ct).ConfigureAwait(false);
        lock (_staggerTimers)
        {
            if (_activated)
            {
                return;
            }

            _activated = true;
        }

        var index = 0;
        foreach (var runtime in _runtimes.Values.OrderBy(r => r.Connection.Name.Default, StringComparer.Ordinal).ThenBy(r => r.Connection.Id.Value))
        {
            var delay = runtime.Connection.Enabled ? _options.StartStagger * index++ : TimeSpan.Zero;
            if (delay <= TimeSpan.Zero)
            {
                await runtime.ActivateAsync().ConfigureAwait(false);
                continue;
            }

            lock (_staggerTimers)
            {
                _staggerTimers.Add(_time.CreateTimer(_ => Observe(runtime.ActivateAsync(), runtime.Connection.Id, "activate"), null, delay, Timeout.InfiniteTimeSpan));
            }
        }

        Observe(DeletePendingSecretsAsync(_shutdown.Token), default, "delete upgrade secrets");
        DriveOpenUpgrades();
        _batchTimer = _time.CreateTimer(_ => Observe(StepBatchesAsync(_shutdown.Token), default, "upgrade batches"), null, _options.RefreshInterval, _options.RefreshInterval);
        _lastPurge = _time.GetUtcNow();
        _watchdog = _time.CreateTimer(_ => Watchdog(), null, _options.WatchdogInterval, _options.WatchdogInterval);
        if (_ownership.IsClustered)
        {
            _refreshTimer = _time.CreateTimer(_ => Refresh(), null, _options.RefreshInterval, _options.RefreshInterval);
        }
    }

    public async Task StopAllAsync(CancellationToken ct)
    {
        _watchdog?.Dispose();
        _batchTimer?.Dispose();
        lock (_staggerTimers)
        {
            _staggerTimers.ForEach(t => t.Dispose());
            _staggerTimers.Clear();
        }

        await StopFollowingAsync().WaitAsync(ct).ConfigureAwait(false);
        await StopUpgradesAsync().WaitAsync(ct).ConfigureAwait(false);
        await Task.WhenAll(_runtimes.Values.Select(r => r.ShutdownAsync())).WaitAsync(ct).ConfigureAwait(false);
    }

    public bool Loaded => Volatile.Read(ref _loaded);

    public IReadOnlyList<Connection> List() => [.. _runtimes.Values.Select(r => r.Connection).OrderBy(c => c.Name.Default, StringComparer.Ordinal)];

    public Result<Connection> Get(ConnectionId id) =>
        _runtimes.TryGetValue(id, out var runtime) ? runtime.Connection : IntegrationErrors.ConnectionNotFoundError(id);

    public ConnectionStatus GetStatus(ConnectionId id) =>
        _runtimes.TryGetValue(id, out var runtime)
            ? runtime.Status with { UpdateAvailable = AvailableUpdate(runtime.Connection) }
            : new ConnectionStatus(id, ConnectionState.Disabled, null, _time.GetUtcNow(), 0, null, ConnectionCounters.Zero);

    public async Task<Result<ConnectionId>> CreateAsync(NewConnection request, ChangeContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(ctx);
        await LoadAsync(ct).ConfigureAwait(false);
        var package = ResolvePackage(request.PackageId, request.PackageVersion);
        if (!package.TryGetValue(out var info, out var error))
        {
            return error;
        }

        var fields = new List<FieldError>();
        fields.AddRange(NameRules.Validate(request.Name.Default, "/name"));
        var schema = CheckConnector(info, request.ServerType, fields);
        CheckSettings(schema, request.Settings, fields);
        CheckSecrets(schema, request.SecretValues, creating: true, fields);
        CheckLocation(request.LocationId, fields);
        if (fields.Count > 0)
        {
            return CommonErrors.ValidationFailed(fields);
        }

        var hostMode = request.HostMode ?? DefaultHostMode(info);
        if ((CheckHostMode(info, hostMode) ?? _host.CheckPlacement(hostMode, request.HostId)) is { } refused)
        {
            return refused;
        }

        var admitted = _admission.Admit(info, request.ServerType);
        if (!admitted.IsSuccess)
        {
            return admitted.Error;
        }

        var id = ConnectionId.New();
        var created = await StoreSecretsAsync(id, schema!, request.SecretValues, ct).ConfigureAwait(false);
        if (!created.TryGetValue(out var secrets, out error))
        {
            return error;
        }

        var connection = new Connection(id, request.Name, info.Id, info.Version, request.ServerType, request.Settings.Clone(), secrets, request.LocationId,
            hostMode, request.HostId, request.StartNow, request.AutoImport, Connection.DefaultDescribeInterval, null, 1);
        ConnectionRuntime runtime;
        var gate = _locks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            try
            {
                await _repository.InsertAsync(connection, ct).ConfigureAwait(false);
            }
            catch
            {
                await DeleteSecretsAsync(id, secrets.Values).ConfigureAwait(false);
                throw;
            }

            runtime = Add(connection);
        }
        finally
        {
            gate.Release();
        }

        _acts?.Created(connection, ctx);
        DeclareConnections();
        LogChanged(id, connection, "created", ctx);
        if (_activated)
        {
            await runtime.ActivateAsync().ConfigureAwait(false);
        }

        return id;
    }

    public async Task<Result> UpdateAsync(ConnectionId id, ConnectionUpdate update, long expectedVersion, ChangeContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentNullException.ThrowIfNull(ctx);
        return await WithConnectionAsync(id, async runtime =>
        {
            if (await UpgradingAsync(id, ct).ConfigureAwait(false) is { } busy)
            {
                return busy;
            }

            var current = runtime.Connection;
            if (current.Version != expectedVersion)
            {
                return CommonErrors.VersionConflict(expectedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    current.Version.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            var fields = new List<FieldError>();
            if (update.Name is { } name)
            {
                fields.AddRange(NameRules.Validate(name.Default, "/name"));
            }

            var schema = _packages.GetSettingsSchema(current.PackageId, current.PackageVersion, current.ServerType).TryGetValue(out var s, out _) ? s : null;
            if (update.Settings is { } settings)
            {
                CheckSettings(schema, settings, fields);
            }

            if (update.SecretValues is { } secretValues)
            {
                CheckSecrets(schema, secretValues, creating: false, fields);
            }

            if (update.LocationId is { } location)
            {
                CheckLocation(location, fields);
            }

            if (update.DescribeInterval is { } interval && interval < TimeSpan.FromMinutes(1))
            {
                fields.Add(FieldError.Create("/describeInterval", CommonErrorCodes.ValueOutOfRange, ("min", "PT1M")));
            }

            if (fields.Count > 0)
            {
                return CommonErrors.ValidationFailed(fields);
            }

            if (update.HostMode is { } mode && _packages.Get(current.PackageId, current.PackageVersion).TryGetValue(out var info, out _)
                && CheckHostMode(info, mode) is { } refused)
            {
                return refused;
            }

            if ((update.HostMode is not null || update.HostId is not null)
                && _host.CheckPlacement(update.HostMode ?? current.HostMode, HostIdAfter(current, update)) is { } misplaced)
            {
                return misplaced;
            }

            // New secrets are stored first; the old ones are deleted only once the new row is committed.
            var secrets = new Dictionary<string, SecretId>(current.Secrets, StringComparer.Ordinal);
            var replaced = new List<SecretId>();
            var added = new List<SecretId>();
            if (update.SecretValues is { } values)
            {
                var toStore = values.Where(v => v.Value.Length > 0).ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal);
                var stored = await StoreSecretsAsync(id, schema!, toStore, ct).ConfigureAwait(false);
                if (!stored.TryGetValue(out var newSecrets, out var storeError))
                {
                    return storeError;
                }

                added.AddRange(newSecrets.Values);
                foreach (var (field, value) in values)
                {
                    if (secrets.Remove(field, out var old))
                    {
                        replaced.Add(old);
                    }

                    if (newSecrets.TryGetValue(field, out var fresh))
                    {
                        secrets[field] = fresh;
                    }
                }
            }

            var next = current with
            {
                Name = update.Name ?? current.Name,
                Settings = update.Settings?.Clone() ?? current.Settings,
                Secrets = secrets,
                LocationId = update.LocationId ?? current.LocationId,
                Enabled = update.Enabled ?? current.Enabled,
                AutoImport = update.AutoImport ?? current.AutoImport,
                HostMode = update.HostMode ?? current.HostMode,
                HostId = HostIdAfter(current, update),
                DescribeInterval = update.DescribeInterval ?? current.DescribeInterval,
            };
            Connection? saved;
            try
            {
                saved = await _repository.UpdateAsync(next, expectedVersion, ct).ConfigureAwait(false);
            }
            catch
            {
                await DeleteSecretsAsync(id, added).ConfigureAwait(false);
                throw;
            }

            if (saved is null)
            {
                await DeleteSecretsAsync(id, added).ConfigureAwait(false);
                return CommonErrors.VersionConflict(expectedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), "newer");
            }

            _acts?.Updated(current, saved, ctx);
            if (saved.Enabled != current.Enabled)
            {
                AuditEnabled(saved, ctx);
            }

            await DeleteSecretsAsync(id, replaced).ConfigureAwait(false);
            await runtime.ReconfigureAsync(saved, update.NeedsRestart).ConfigureAwait(false);
            if (update.Enabled == true)
            {
                await runtime.StartAsync().ConfigureAwait(false);
            }

            LogChanged(id, saved, "updated", ctx);
            return Result.Success();
        }, ct).ConfigureAwait(false);
    }

    public async Task<Result> DeleteAsync(ConnectionId id, bool deleteDevices, ChangeContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return await WithConnectionAsync(id, async runtime =>
        {
            if (await UpgradingAsync(id, ct).ConfigureAwait(false) is { } busy)
            {
                return busy;
            }

            // What cannot be done is found before the connection stops: a server another node created, a database that does not answer.
            if (_registryCatchUp is not null)
            {
                await _registryCatchUp.CatchUpAsync(ct).ConfigureAwait(false);
            }

            if (!deleteDevices && ContentsOf(id) is { Servers: > 0 } has)
            {
                return IntegrationErrors.NotEmpty(has.Servers, has.Devices);
            }

            // The records go with the connection: what they still have to delete is deleted first.
            await DeletePendingSecretsAsync(ct).ConfigureAwait(false);

            // From here on it ends, one way or the other, also when the caller is gone: a large connection takes seconds.
            var connection = runtime.Connection;
            await runtime.DeleteAsync().ConfigureAwait(false);
            Result<ConnectionContents> deleted;
            try
            {
                deleted = await DeleteStoredAsync(connection, deleteDevices, ctx).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await KeepAsync(runtime, connection, ex.GetType().Name).ConfigureAwait(false);
                throw;
            }

            if (!deleted.TryGetValue(out var gone, out var kept))
            {
                await KeepAsync(runtime, connection, kept.Code.Value).ConfigureAwait(false);
                return kept;
            }

            _acts?.Deleted(connection, gone.Servers, gone.Devices, ctx);

            await DeleteSecretsAsync(id, connection.Secrets.Values).ConfigureAwait(false);
            _runtimes.TryRemove(id, out _);
            DeclareConnections();
            await runtime.DisposeAsync().ConfigureAwait(false);
            LogChanged(id, connection, "deleted", ctx);
            return Result.Success();
        }, ct).ConfigureAwait(false);
    }

    /// <summary>What this node knows the connection to have.</summary>
    private ConnectionContents ContentsOf(ConnectionId id)
    {
        var servers = _registry.GetServersOfConnection(id).Select(s => s.Id).ToList();
        return new ConnectionContents(servers.Count, servers.Count == 0 ? 0 : _registry.QueryDevices(new DeviceQuery(Servers: servers), new PageRequest(int.MaxValue)).Items.Count);
    }

    /// <summary>Never devices without their connection, whichever way it is deleted (spec IRT §7.1). Nobody adds one until the transaction ends.</summary>
    private async Task<Result> RefuseWithServersAsync(ConnectionId id, System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction, CancellationToken ct) =>
        !(await _registryWriter.CountOfConnectionAsync(id, connection, transaction, ct).ConfigureAwait(false)).TryGetValue(out var kept, out var busy) ? busy
            : kept.Servers > 0 ? IntegrationErrors.NotEmpty(kept.Servers, kept.Devices)
            : Result.Success();

    private async Task KeepAsync(ConnectionRuntime runtime, Connection connection, string reason)
    {
        IntegrationLog.ConnectionNotDeleted(_logger, connection.Id.Value, reason);
        await runtime.KeepAsync(connection).ConfigureAwait(false);
    }

    /// <summary>
    /// The stored part of a deletion (spec IRT §7.1): the connection and, when asked, its servers with their devices, in one transaction. Never devices
    /// without their connection, nor the reverse. Tried again when another node changed the servers meanwhile.
    /// </summary>
    private async Task<Result<ConnectionContents>> DeleteStoredAsync(Connection deleted, bool deleteDevices, ChangeContext ctx)
    {
        var id = deleted.Id;
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            async Task<Result> DeleteContentsAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction, CancellationToken ct)
            {
                var forgotten = await _registryWriter.DeleteDiscoveredAsync(id, connection, transaction, ct).ConfigureAwait(false);
                return !forgotten.IsSuccess ? forgotten : await (deleteDevices ? DeleteServersAsync(connection, transaction, ct) : RefuseWithServersAsync(id, connection, transaction, ct)).ConfigureAwait(false);
            }

            IPreparedRegistryBatch? prepared = null;
            var changed = false;
            var gone = new ConnectionContents(0, 0);
            async Task<Result> DeleteServersAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction, CancellationToken ct)
            {
                var servers = _registry.GetServersOfConnection(id).OrderByDescending(s => s.ParentId is null ? 0 : 1)
                    .Select(s => new RegistryChange.DeleteServer(s.Id, DeleteDevices: true)).ToList();

                // Also without servers: it locks the registry, so a first part that another node is writing is seen, and a later one is refused (REG §6).
                if (!(await _registryWriter.PrepareAsync(new RegistryChangeBatch([.. servers]), ctx, connection, transaction, ct).ConfigureAwait(false))
                    .TryGetValue(out prepared, out var refused))
                {
                    changed = refused.Code.Value == "registry.server.not_found";
                    return refused;
                }

                // Nobody else writes the registry from here to the end of the transaction, and what is deleted is still there to be counted.
                gone = ContentsOf(id);
                changed = prepared.Staged.GetServersOfConnection(id).Count > 0;
                return changed ? RegistryErrors.WriteBusy() : Result.Success();
            }

            Result result;
            try
            {
                result = await _repository.DeleteAsync(id, DeleteContentsAsync, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The answer to the commit can get lost: what is stored says what happened.
                if (!await IsGoneAsync(deleted, gone, ctx).ConfigureAwait(false))
                {
                    prepared?.Abort();
                    throw;
                }

                result = Result.Success();
            }

            if (result.IsSuccess)
            {
                prepared?.Complete();
                return gone;
            }

            prepared?.Abort();
            if (!changed || attempt == maxAttempts)
            {
                return result.Error;
            }
        }
    }

    private async Task<bool> IsGoneAsync(Connection connection, ConnectionContents contents, ChangeContext ctx)
    {
        var id = connection.Id;
        try
        {
            return await _repository.GetAsync(id, CancellationToken.None).ConfigureAwait(false) is null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The first failure counts, and the connection runs on. Whether it still exists is asked until the database answers.
            var secrets = _runtimes.TryGetValue(id, out var runtime) ? runtime.Connection.Secrets.Values.ToList() : [];
            Observe(SettleDeletionAsync(connection, contents, ctx, secrets, _shutdown.Token), id, "settle a deletion");
            return false;
        }
    }

    /// <summary>
    /// Ends a deletion of which nobody knows whether it was written: when the row is gone, the rest goes too. A single node has no other timer that
    /// would find out.
    /// </summary>
    private async Task SettleDeletionAsync(Connection connection, ConnectionContents contents, ChangeContext ctx, List<SecretId> secrets, CancellationToken ct)
    {
        var id = connection.Id;
        while (true)
        {
            await Task.Delay(_options.RefreshInterval, _time, ct).ConfigureAwait(false);
            try
            {
                using var timeout = new CancellationTokenSource(_options.RefreshTimeout, _time);
                using var reading = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                if (await _repository.GetAsync(id, reading.Token).ConfigureAwait(false) is not null)
                {
                    return;
                }

                if (_registryCatchUp is not null)
                {
                    await _registryCatchUp.CatchUpAsync(reading.Token).ConfigureAwait(false);
                }

                await SyncAsync(id, reading.Token).ConfigureAwait(false);
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
            {
                // The database is still away.
            }
        }

        _acts?.Deleted(connection, contents.Servers, contents.Devices, ctx);
        await DeleteSecretsAsync(id, secrets).ConfigureAwait(false);
    }

    public Task<Result> StartAsync(ConnectionId id, ChangeContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        // Started by hand: a connection that failed over to a backup host goes back to its own (IHO §9).
        _host.Forget(id);
        return SetEnabledAsync(id, true, ctx, ct);
    }

    public Task<Result> StopAsync(ConnectionId id, ChangeContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return SetEnabledAsync(id, false, ctx, ct);
    }

    public async Task<Result> RestartAsync(ConnectionId id, ChangeContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (!_runtimes.TryGetValue(id, out var runtime))
        {
            return IntegrationErrors.ConnectionNotFoundError(id);
        }

        if (!runtime.Connection.Enabled)
        {
            return IntegrationErrors.NotRunning(id, ConnectionColumns.StateText(runtime.Status.State));
        }

        if (await UpgradingAsync(id, ct).ConfigureAwait(false) is { } busy)
        {
            return busy;
        }

        // Restarted by hand: a connection that failed over to a backup host goes back to its own (IHO §9).
        _host.Forget(id);
        var restarting = runtime.RestartAsync();

        // Before the wait, which the caller may give up while the restart goes on.
        _acts?.Connection("integrations.connectionRestarted", id, ctx.Actor, ctx.Origin);
        await restarting.WaitAsync(ct).ConfigureAwait(false);
        return Result.Success();
    }

    public async Task<ConnectionTestResult> TestAsync(TestConnectionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ResolvePackage(request.PackageId, request.PackageVersion).TryGetValue(out var info, out var error))
        {
            return ConnectionTestResult.Failed(FailureCategory.InvalidSettings, ConnectorMessage.Of("packageUnavailable", ("code", error.Code.Value)));
        }

        var fields = new List<FieldError>();
        var schema = CheckConnector(info, request.ServerType, fields);
        CheckSettings(schema, request.Settings, fields);
        if (schema is null || fields.Count > 0)
        {
            return ConnectionTestResult.Failed(FailureCategory.InvalidSettings, ConnectorMessage.Of("invalidSettings", ("fields", string.Join(",", fields.Select(f => f.Path)))));
        }

        var existingRuntime = request.ExistingConnection is { } existing && _runtimes.TryGetValue(existing, out var runtime) ? runtime : null;
        var stored = existingRuntime?.Connection.Secrets ?? new Dictionary<string, SecretId>();
        var id = request.ExistingConnection ?? ConnectionId.New();

        // A test runs where the connection runs (a new one: where it would run by default).
        var connection = new Connection(id, LocalizedName.Of("test"), info.Id, info.Version, request.ServerType, request.Settings, stored, default,
            existingRuntime?.Connection.HostMode ?? DefaultHostMode(info), existingRuntime?.Connection.HostId, true, false, Connection.DefaultDescribeInterval, null, 0);
        if (!(await ConnectorCall.RunAsync(() => Task.FromResult(_host.Create(connection)), _options.InitializeTimeout, _time).ConfigureAwait(false))
            .TryGetValue(out var hosted, out error))
        {
            return ConnectionTestResult.Failed(FailureCategory.InvalidSettings, ConnectorMessage.Of("packageUnavailable", ("code", error.Code.Value)));
        }

        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var store = new ConnectionStore(id, new InMemoryConnectionRepository(), _logger);
        var services = _contexts.Create(connection, schema, hosted, store, new ConnectionCounterSource(), (_, _) => { }, _ => { }, stopping.Token,
            request.SecretValues, loadDevices: false);
        try
        {
            var initialized = await ConnectorCall.RunAsync(() => hosted.Connector.InitializeAsync(services.Context, stopping.Token).AsTask(), _options.InitializeTimeout, _time)
                .ConfigureAwait(false);
            if (!initialized.IsSuccess)
            {
                return ConnectionTestResult.Failed(FailureCategory.InvalidSettings, ConnectorMessage.Of("invalidSettings", ("code", initialized.Error.Code.Value)));
            }

            return await ConnectorCall.RunAsync(() => hosted.Connector.TestAsync(stopping.Token).AsTask(), _options.TestTimeout, _time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return ConnectionTestResult.Failed(FailureCategory.Timeout, ConnectorMessage.Of("testTimeout"));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            IntegrationLog.ConnectorFaulted(_logger, id.Value, "test: " + ex.GetType().FullName + ": " + ex.Message);
            return ConnectionTestResult.Failed(FailureCategory.InternalError, ConnectorMessage.Of("connectorError", ("exception", HostingErrors.ExceptionTypeOf(ex))));
        }
        finally
        {
            await stopping.CancelAsync().ConfigureAwait(false);
            try
            {
                await ConnectorCall.RunAsync(async () =>
                {
                    await hosted.Connector.DisposeAsync().ConfigureAwait(false);
                    return true;
                }, _options.StopTimeout, _time).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or not OperationCanceledException)
            {
                IntegrationLog.ConnectorAbandoned(_logger, id.Value);
            }

            await services.ReleaseAsync(TimeSpan.Zero).ConfigureAwait(false);
            hosted.Release?.Dispose();
        }
    }

    public async Task<Result<InventorySnapshot>> DiscoverAsync(ConnectionId id, IProgress<DiscoveryProgress>? progress, CancellationToken ct)
    {
        if (!_runtimes.TryGetValue(id, out var runtime))
        {
            return IntegrationErrors.ConnectionNotFoundError(id);
        }

        return await runtime.CallAsync("discover", (connector, token) => ConnectorFeatures.Has<IDiscovery>(connector, out var discovery)
            ? discovery.DiscoverAsync(progress ?? new Progress<DiscoveryProgress>(), token).AsTask()
            : connector.DescribeAsync(token).AsTask(), _options.DescribeTimeout, ct).ConfigureAwait(false);
    }

    public async Task<Result<ReconciliationResult>> DescribeAndReconcileAsync(ConnectionId id, CancellationToken ct) =>
        _runtimes.TryGetValue(id, out var runtime)
            ? await runtime.DescribeAndReconcileAsync(ct).ConfigureAwait(false)
            : IntegrationErrors.ConnectionNotFoundError(id);

    public async Task<Result> SetProtocolTraceAsync(ConnectionId id, TimeSpan duration, CancellationToken ct)
    {
        if (duration < TimeSpan.Zero || duration > MaxProtocolTrace)
        {
            return CommonErrors.ValidationFailed([FieldError.Create("/duration", CommonErrorCodes.ValueOutOfRange, ("min", "PT0S"), ("max", "PT1H"))]);
        }

        return await WithConnectionAsync(id, async runtime =>
        {
            var current = runtime.Connection;
            var next = current with { ProtocolTraceUntil = duration == TimeSpan.Zero ? null : _time.GetUtcNow() + duration };
            var saved = await _repository.UpdateAsync(next, current.Version, ct).ConfigureAwait(false);
            if (saved is null)
            {
                return CommonErrors.VersionConflict(current.Version.ToString(System.Globalization.CultureInfo.InvariantCulture), "newer");
            }

            await runtime.ReconfigureAsync(saved, restart: false).ConfigureAwait(false);
            return Result.Success();
        }, ct).ConfigureAwait(false);
    }

    public Result<string> GetProtocolTrace(ConnectionId id) =>
        _runtimes.TryGetValue(id, out var runtime) ? runtime.Trace.Render(id.Value) : IntegrationErrors.ConnectionNotFoundError(id);

    public Result<IReadOnlyList<ConnectorDiagnosticAction>> GetDiagnosticActions(ConnectionId id)
    {
        if (!_runtimes.TryGetValue(id, out var runtime))
        {
            return IntegrationErrors.ConnectionNotFoundError(id);
        }

        var connection = runtime.Connection;
        return _packages.Get(connection.PackageId, connection.PackageVersion).TryGetValue(out var package, out var error)
            ? Result.Success(package.Connectors.FirstOrDefault(c => c.ServerType == connection.ServerType)?.DiagnosticActions ?? [])
            : error;
    }

    public Task<IReadOnlyList<ConnectionEvent>> GetEventsAsync(ConnectionId id, DateTimeOffset from, DateTimeOffset until, CancellationToken ct) =>
        _repository.ListEventsAsync(id, from, until, ct);

    public async Task<Result<IReadOnlyList<DiagnosticItem>>> GetDiagnosticsAsync(ConnectionId id, CancellationToken ct)
    {
        if (!_runtimes.TryGetValue(id, out var runtime))
        {
            return IntegrationErrors.ConnectionNotFoundError(id);
        }

        if (runtime.Running is { Hosted: { } diagnosed } && !ConnectorFeatures.Has<IDiagnostics>(diagnosed.Connector))
        {
            return Error.Unprocessable(IntegrationErrors.NotSupported, ("feature", "diagnostics"));
        }

        return await runtime.CallAsync("diagnostics", (connector, token) => ((IDiagnostics)connector).GetDiagnosticsAsync(token).AsTask(), _options.TestTimeout, ct)
            .ConfigureAwait(false);
    }

    public async Task<Result<ConnectorMessage>> RunDiagnosticActionAsync(ConnectionId id, string actionId, JsonElement args, bool confirmed, ChangeContext context, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(actionId);
        ArgumentNullException.ThrowIfNull(context);
        if (!_runtimes.TryGetValue(id, out var runtime))
        {
            return IntegrationErrors.ConnectionNotFoundError(id);
        }

        if (runtime.Running is { Hosted: { } diagnosed } && !ConnectorFeatures.Has<IDiagnostics>(diagnosed.Connector))
        {
            return Error.Unprocessable(IntegrationErrors.NotSupported, ("feature", "diagnostics"));
        }

        if (!GetDiagnosticActions(id).TryGetValue(out var actions, out var unavailable))
        {
            return unavailable;
        }

        // An action the manifest does not declare is refused: nobody could tell whether it writes to a device.
        if (actions.FirstOrDefault(a => a.Id == actionId) is not { } action)
        {
            return Error.NotFound(IntegrationErrors.DiagnosticActionUnknown, ("action", actionId));
        }

        // Checked before the call: arguments a connector cannot read could fault the running connection.
        if (action.Parameters is { } parameters)
        {
            var schema = new ParameterSchema(parameters);
            args = schema.ApplyDefaults(args);
            var problems = schema.Validate(args);
            if (problems.Count > 0)
            {
                return CommonErrors.ValidationFailed([.. problems.Select(p => p with { Path = "/args" + p.Path })]);
            }
        }

        if (action.WritesToDevice && !confirmed)
        {
            return Error.Unprocessable(IntegrationErrors.ConfirmationRequired, ("action", actionId));
        }

        // Audited once the connector was asked, whatever came of it: a caller who goes away does not undo the action.
        var asked = false;
        string? refusal = "cancelled";
        try
        {
            var ran = await runtime.CallAsync("diagnosticAction", async (connector, token) =>
            {
                asked = true;
                return await ((IDiagnostics)connector).RunActionAsync(actionId, args, token).ConfigureAwait(false);
            }, _options.DiagnosticActionTimeout, ct).ConfigureAwait(false);
            var result = ran.TryGetValue(out var answered, out var error) ? answered : error;
            refusal = result.IsSuccess ? null : result.Error.Code.Value;
            return result;
        }
        finally
        {
            if (asked && _audit is not null)
            {
                await _audit.WriteAsync(new AuditRecord(new AuditAction("integrations.diagnosticActionRun"), refusal is null ? AuditOutcome.Success : AuditOutcome.Failure,
                    context.Actor is { } actor ? AuditActor.User(actor.Value, actor.Value.ToString("D")) : AuditActor.System(context.Origin),
                    [new AuditObjectRef("integrations.connection", id.Value)], null,
                    JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["action"] = actionId, ["args"] = args, ["writesToDevice"] = action.WritesToDevice, ["error"] = refusal })), CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
    }

    // ---- IConnectionCommandChannel ----

    public ValueTask<ConnectorCommandResult> ExecuteAsync(ConnectionId connection, ConnectorCommand command, CancellationToken ct) =>
        _runtimes.TryGetValue(connection, out var runtime)
            ? runtime.ExecuteAsync(command, ct)
            : ValueTask.FromResult(ConnectorCommandResult.Failed(FailureCategory.ConnectionDown, ConnectorMessage.Of("connectionDown")));

    public ValueTask<ConnectorCommandResult> ExecuteAsync(ConnectionId connection, ConnectorCommand command, ulong? fencingToken, CancellationToken ct) =>
        IsStale(connection, fencingToken) is { } stale ? ValueTask.FromResult(stale) : ExecuteAsync(connection, command, ct);

    public async ValueTask<IReadOnlyList<ConnectorCommandResult>> ExecuteBatchAsync(
        ConnectionId connection, IReadOnlyList<ConnectorCommand> commands, ulong? fencingToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(commands);
        return IsStale(connection, fencingToken) is { } stale
            ? [.. commands.Select(_ => stale)]
            : await ExecuteBatchAsync(connection, commands, ct).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<ConnectorCommandResult>> ExecuteBatchAsync(ConnectionId connection, IReadOnlyList<ConnectorCommand> commands, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(commands);
        return _runtimes.TryGetValue(connection, out var runtime)
            ? await runtime.ExecuteBatchAsync(commands, ct).ConfigureAwait(false)
            : [.. commands.Select(_ => ConnectorCommandResult.Failed(FailureCategory.ConnectionDown, ConnectorMessage.Of("connectionDown")))];
    }

    public bool SupportsBatch(ConnectionId connection) => _runtimes.TryGetValue(connection, out var runtime) && runtime.SupportsBatch;

    // ---- IPackageConnections (the catalogue) ----

    public bool IsInUse(PackageId id, SemVersion version) =>
        _runtimes.Values.Any(r => r.Connection.PackageId == id && r.Connection.PackageVersion == version) || IsUpgradeVersion(id, version);

    public async Task StopForPackageAsync(PackageId id, SemVersion version, string reason, CancellationToken ct)
    {
        var affected = _runtimes.Values.Where(r => r.Connection.PackageId == id && r.Connection.PackageVersion == version).ToList();
        await Task.WhenAll(affected.Select(r => r.SetPackageAvailableAsync(false, reason))).WaitAsync(ct).ConfigureAwait(false);
    }

    async Task<IReadOnlyList<PackageUser>> IPackageConnections.ListUsersAsync(PackageId id, SemVersion version, CancellationToken ct) =>
        await ListPackageUsersAsync(id, version, ct).ConfigureAwait(false);

    internal async Task<IReadOnlyList<PackageUser>> ListPackageUsersAsync(PackageId id, SemVersion version, CancellationToken ct)
    {
        var connections = await _repository.ListAsync(ct).ConfigureAwait(false);
        var open = _upgrades is null ? [] : await _upgrades.ListOpenAsync(ct).ConfigureAwait(false);
        return
        [
            .. connections
                .Where(c => c.PackageId == id && (c.PackageVersion == version || open.Any(u => u.Connection == c.Id && (u.From == version || u.To == version))))
                .Select(c => new PackageUser(c.Id.Value, c.Name.Default)),
        ];
    }

    // ---- IIngestFloodingListener ----

    public void OnFloodingChanged(ConnectionId connection, bool flooding, int pending)
    {
        if (_runtimes.TryGetValue(connection, out var runtime))
        {
            runtime.OnFlooding(flooding, pending);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _packages.Changed -= OnPackageChanged;
        _registry.Changed -= OnRegistryChanged;
        _host.HostChanged -= OnHostChanged;
        _ownership.Changed -= OnOwnershipChanged;
        await StopFollowingAsync().ConfigureAwait(false);
        await StopUpgradesAsync().ConfigureAwait(false);
        await _shutdown.CancelAsync().ConfigureAwait(false);
        _batchTimer?.Dispose();
        _watchdog?.Dispose();
        lock (_staggerTimers)
        {
            _staggerTimers.ForEach(t => t.Dispose());
            _staggerTimers.Clear();
        }

        await _ptz.DisposeAsync().ConfigureAwait(false);
        await Task.WhenAll(_runtimes.Values.Select(r => r.ShutdownAsync())).ConfigureAwait(false);
        foreach (var runtime in _runtimes.Values)
        {
            await runtime.DisposeAsync().ConfigureAwait(false);
        }

        _runtimes.Clear();
        _shutdown.Dispose();
        _following.Dispose();
        _loadGate.Dispose();
        foreach (var gate in _locks.Values)
        {
            gate.Dispose();
        }
    }

    // ---- Transactional writes (CFG §7.1) ----

    public async Task<Result<IPreparedConnectionBatch>> PrepareAsync(IReadOnlyList<ConnectionChange> changes, ChangeContext context,
        System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(context);
        if (_repository is not IConnectionTransactionalRepository transactional)
        {
            return Error.Create(ErrorKind.Unavailable, CommonErrorCodes.Unavailable.Value, ("service", "integrations.transaction"));
        }

        await LoadAsync(ct).ConfigureAwait(false);
        var ids = changes.Select(c => c switch
        {
            ConnectionChange.UpdateConnection u => u.Id,
            ConnectionChange.DeleteConnection d => d.Id,
            _ => throw new ArgumentException("Unknown change.", nameof(changes)),
        }).Distinct().OrderBy(i => i.Value).ToList();
        var held = new List<SemaphoreSlim>();
        try
        {
            foreach (var id in ids)
            {
                var gate = _locks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
                if (!await WaitForChangeAsync(gate, ct).ConfigureAwait(false))
                {
                    return RegistryErrors.WriteBusy();
                }

                held.Add(gate);
                if (_ownership.IsClustered)
                {
                    await SyncLockedAsync(id, ct).ConfigureAwait(false);
                }
            }

            var after = new Dictionary<ConnectionId, Connection>();
            var deleted = new List<Connection>();
            foreach (var change in changes)
            {
                var id = change is ConnectionChange.UpdateConnection u ? u.Id : ((ConnectionChange.DeleteConnection)change).Id;
                if (!_runtimes.TryGetValue(id, out var runtime))
                {
                    return IntegrationErrors.ConnectionNotFoundError(id);
                }

                if (await UpgradingAsync(id, ct).ConfigureAwait(false) is { } busy)
                {
                    return busy;
                }

                var current = runtime.Connection;
                if (change is ConnectionChange.DeleteConnection del)
                {
                    var empty = await RefuseWithServersAsync(id, connection, transaction, ct).ConfigureAwait(false);
                    if (!empty.IsSuccess)
                    {
                        return empty.Error;
                    }

                    var forgotten = await _registryWriter.DeleteDiscoveredAsync(id, connection, transaction, ct).ConfigureAwait(false);
                    if (!forgotten.IsSuccess)
                    {
                        return forgotten.Error;
                    }

                    if (!await transactional.DeleteAsync(id, del.ExpectedVersion, connection, transaction, ct).ConfigureAwait(false))
                    {
                        return CommonErrors.VersionConflict(del.ExpectedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), current.Version.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }

                    deleted.Add(current);
                    continue;
                }

                var update = (ConnectionChange.UpdateConnection)change;
                if (!BuildUpdated(current, update.Update, update.ExpectedVersion).TryGetValue(out var next, out var error))
                {
                    return error;
                }

                var saved = await transactional.UpdateAsync(next, update.ExpectedVersion, connection, transaction, ct).ConfigureAwait(false);
                if (saved is null)
                {
                    return CommonErrors.VersionConflict(update.ExpectedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), current.Version.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }

                after[id] = saved;
            }

            var batch = new PreparedConnectionBatch(this, changes, after, deleted, held, context);
            held = [];
            return batch;
        }
        finally
        {
            foreach (var gate in held)
            {
                gate.Release();
            }
        }
    }

    /// <summary>
    /// Waits for a change of the connection, but not for ever: a publish holds the registry here, and a deletion that has the connection waits for the
    /// registry. The draft is then open again and the deletion goes on.
    /// </summary>
    private async Task<bool> WaitForChangeAsync(SemaphoreSlim gate, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(PublishWait, _time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            await gate.WaitAsync(either.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Validates a configuration update (no secrets) against the current connection; the result is the row to store.</summary>
    internal Result<Connection> BuildUpdated(Connection current, ConnectionUpdate update, long expectedVersion)
    {
        if (current.Version != expectedVersion)
        {
            return CommonErrors.VersionConflict(expectedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                current.Version.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        var fields = new List<FieldError>();
        if (update.SecretValues is not null)
        {
            fields.Add(FieldError.Create("/secrets", CommonErrorCodes.ValueOutOfRange));
        }

        if (update.Name is { } name)
        {
            fields.AddRange(NameRules.Validate(name.Default, "/name"));
        }

        var schema = _packages.GetSettingsSchema(current.PackageId, current.PackageVersion, current.ServerType).TryGetValue(out var s, out _) ? s : null;
        if (update.Settings is { } settings)
        {
            CheckSettings(schema, settings, fields);
        }

        if (update.LocationId is { } location)
        {
            CheckLocation(location, fields);
        }

        if (update.DescribeInterval is { } interval && interval < TimeSpan.FromMinutes(1))
        {
            fields.Add(FieldError.Create("/describeInterval", CommonErrorCodes.ValueOutOfRange, ("min", "PT1M")));
        }

        if (fields.Count > 0)
        {
            return CommonErrors.ValidationFailed(fields);
        }

        if (update.HostMode is { } mode && _packages.Get(current.PackageId, current.PackageVersion).TryGetValue(out var info, out _)
            && CheckHostMode(info, mode) is { } refused)
        {
            return refused;
        }

        if ((update.HostMode is not null || update.HostId is not null)
            && _host.CheckPlacement(update.HostMode ?? current.HostMode, HostIdAfter(current, update)) is { } misplaced)
        {
            return misplaced;
        }

        return current with
        {
            Name = update.Name ?? current.Name,
            Settings = update.Settings?.Clone() ?? current.Settings,
            LocationId = update.LocationId ?? current.LocationId,
            Enabled = update.Enabled ?? current.Enabled,
            AutoImport = update.AutoImport ?? current.AutoImport,
            HostMode = update.HostMode ?? current.HostMode,
            HostId = HostIdAfter(current, update),
            DescribeInterval = update.DescribeInterval ?? current.DescribeInterval,
        };
    }

    private sealed class PreparedConnectionBatch(ConnectionManager owner, IReadOnlyList<ConnectionChange> changes, Dictionary<ConnectionId, Connection> after,
        List<Connection> deleted, List<SemaphoreSlim> held, ChangeContext context) : IPreparedConnectionBatch
    {
        private int _done;

        public IReadOnlyDictionary<ConnectionId, Connection> After => after;

        public async Task CompleteAsync(CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _done, 1) != 0)
            {
                return;
            }

            try
            {
                foreach (var change in changes)
                {
                    if (change is ConnectionChange.UpdateConnection update && after.TryGetValue(update.Id, out var saved) && owner._runtimes.TryGetValue(update.Id, out var runtime))
                    {
                        await runtime.ReconfigureAsync(saved, update.Update.NeedsRestart).ConfigureAwait(false);
                        if (update.Update.Enabled == true)
                        {
                            await runtime.StartAsync().ConfigureAwait(false);
                        }

                        owner.LogChanged(update.Id, saved, "updated", context);
                    }
                }

                foreach (var connection in deleted)
                {
                    if (owner._runtimes.TryGetValue(connection.Id, out var runtime))
                    {
                        await runtime.DeleteAsync().ConfigureAwait(false);
                        await owner.DeleteSecretsAsync(connection.Id, connection.Secrets.Values).ConfigureAwait(false);
                        owner._runtimes.TryRemove(connection.Id, out _);
                        await runtime.DisposeAsync().ConfigureAwait(false);
                        owner.LogChanged(connection.Id, connection, "deleted", context);
                    }
                }
            }
            finally
            {
                owner.DeclareConnections();
                Release();
            }
        }

        public void Abort()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                Release();
            }
        }

        private void Release()
        {
            foreach (var gate in held)
            {
                gate.Release();
            }
        }
    }

    // ---- Helpers ----

    /// <summary>
    /// The fencing check of a command dispatch (spec CLU §5): in a cluster, a command is executed only by the node that holds
    /// the connection's lease, and only with that lease's token; an older token comes from a stale dispatcher, a newer one
    /// means this node's lease is being replaced.
    /// </summary>
    private ConnectorCommandResult? IsStale(ConnectionId connection, ulong? fencingToken)
    {
        if (!_ownership.IsClustered)
        {
            return null;
        }

        var current = _ownership.OwnsConnection(connection) ? _ownership.ConnectionFence(connection) : null;
        if (current is not null && fencingToken == current)
        {
            return null;
        }

        IntegrationLog.StaleFence(_logger, connection.Value, fencingToken ?? 0, current ?? 0);
        return ConnectorCommandResult.Failed(FailureCategory.ConnectionDown, ConnectorMessage.Of(CommandNotDone.NotGiven));
    }

    /// <summary>Tells the cluster which connections are enabled, so that they are placed on nodes (spec CLU §6).</summary>
    private void DeclareConnections()
    {
        if (_ownership.IsClustered)
        {
            // One at a time: an older list never replaces a newer one.
            lock (_declareGate)
            {
                _ownership.DeclareConnections([.. _runtimes.Values.Where(r => r.Connection.Enabled).Select(r => r.Connection.Id)]);
            }
        }
    }

    // ---- Changes made on other nodes (spec IRT §7.6) ----

    /// <summary>Adds the runtime of a stored connection, with the ownership of this moment.</summary>
    private ConnectionRuntime Add(Connection connection)
    {
        var runtime = new ConnectionRuntime(connection, _services, this);
        lock (_ownershipGate)
        {
            runtime.InitializeOwned(_ownership.OwnsConnection(connection.Id));
            _runtimes[connection.Id] = runtime;
        }

        return runtime;
    }

    private async Task<ConnectionRuntime> AddAsync(Connection connection)
    {
        var runtime = Add(connection);
        if (!IsPackageActive(connection))
        {
            IntegrationLog.ConnectionLoadFailed(_logger, connection.Id.Value, $"package {connection.PackageId}@{connection.PackageVersion} is not active");
            await ReconcilePackageAsync(runtime).ConfigureAwait(false);
        }

        return runtime;
    }

    /// <summary>Starts a connection whose package version is here, or says why it still waits (spec IRT §4.6).</summary>
    private Task ReconcilePackageAsync(ConnectionRuntime runtime)
    {
        var connection = runtime.Connection;

        // One question: between two the version can arrive.
        return _packages.WhyNotActive(connection.PackageId, connection.PackageVersion) is { } absence
            ? runtime.SetPackageAvailableAsync(false, absence.Reason, absence.Code)
            : runtime.SetPackageAvailableAsync(true, "packageEnabled");
    }

    /// <summary>The timer of the reads: one runs at a time.</summary>
    private void Refresh()
    {
        if (_refresh.IsCompleted && !_following.IsCancellationRequested)
        {
            _refresh = RefreshAsync(_following.Token);
        }
    }

    /// <summary>
    /// Compares the stored versions with those of this node and takes over what differs. The table is the only source, so a read
    /// that failed is made up for by the next one.
    /// </summary>
    private async Task RefreshAsync(CancellationToken ct)
    {
        try
        {
            IReadOnlyDictionary<ConnectionId, long> stored;
            using (var timeout = new CancellationTokenSource(_options.RefreshTimeout, _time))
            using (var reading = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token))
            {
                stored = await _repository.ListVersionsAsync(reading.Token).ConfigureAwait(false);
            }

            var changed = stored.Where(s => !_runtimes.TryGetValue(s.Key, out var runtime) || runtime.Connection.Version != s.Value).Select(s => s.Key)
                .Concat(_runtimes.Keys.Where(id => !stored.ContainsKey(id))).ToList();
            await Task.WhenAll(changed.Select(id => SyncAsync(id, ct))).ConfigureAwait(false);
            await FollowUpgradesAsync(ct).ConfigureAwait(false);
            await Task.WhenAll(_runtimes.Values.Where(r => r.AwaitsPackage).Select(ReconcilePackageAsync)).ConfigureAwait(false);
            _refreshFailed = false;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // The node stops.
        }
        catch (Exception ex)
        {
            if (!_refreshFailed)
            {
                IntegrationLog.OtherNodesNotRead(_logger, ex, "connections");
            }

            _refreshFailed = true;
        }
    }

    private async Task SyncAsync(ConnectionId id, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await SyncLockedAsync(id, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Reads the row of a connection and takes it over; the caller holds the connection's lock.</summary>
    private async Task SyncLockedAsync(ConnectionId id, CancellationToken ct)
    {
        var stored = await _repository.GetAsync(id, ct).ConfigureAwait(false);
        _runtimes.TryGetValue(id, out var runtime);
        if (stored is null)
        {
            if (runtime is not null)
            {
                await runtime.DeleteAsync(byOtherNode: true).ConfigureAwait(false);
                _runtimes.TryRemove(id, out _);
                DeclareConnections();
                await runtime.DisposeAsync().ConfigureAwait(false);
                IntegrationLog.ConnectionChangedElsewhere(_logger, id.Value, "deleted");
            }

            return;
        }

        if (runtime is null)
        {
            runtime = await AddAsync(stored).ConfigureAwait(false);
            DeclareConnections();
            IntegrationLog.ConnectionChangedElsewhere(_logger, id.Value, "created");
            if (_activated)
            {
                await runtime.ActivateAsync().ConfigureAwait(false);
            }
        }
        else if (runtime.Connection.Version != stored.Version)
        {
            await runtime.FollowAsync(stored).ConfigureAwait(false);
            DeclareConnections();
            IntegrationLog.ConnectionChangedElsewhere(_logger, id.Value, "changed");
        }
    }

    /// <summary>
    /// Reads a gained connection before it starts here. Without the database it starts as this node knows it, which is at most a
    /// refresh old; a loss meanwhile wins.
    /// </summary>
    private async Task TakeOverAsync(ConnectionId id, long change)
    {
        try
        {
            using var timeout = new CancellationTokenSource(_options.RefreshTimeout, _time);
            using var reading = CancellationTokenSource.CreateLinkedTokenSource(_following.Token, timeout.Token);
            await SyncAsync(id, reading.Token).ConfigureAwait(false);
        }
        catch (Exception) when (_following.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            IntegrationLog.TakenOverUnread(_logger, ex, id.Value);
        }

        await TakeUpUpgradeAsync(id).ConfigureAwait(false);
        Task applied;
        lock (_ownershipGate)
        {
            if (_ownershipChanges.GetValueOrDefault(id) != change || !_runtimes.TryGetValue(id, out var runtime))
            {
                return;
            }

            applied = runtime.SetOwnedAsync(true);
        }

        await applied.ConfigureAwait(false);
        DriveOpenUpgrades();
    }

    private async Task StopFollowingAsync()
    {
        _refreshTimer?.Dispose();
        await _following.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll([_refresh, .. _takeovers.Keys]).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private void OnOwnershipChanged(WorkOwnershipChange change)
    {
        if (change.Work.IsPartition)
        {
            return;
        }

        // The order of the events is the order of the changes in the runtime, although a gain reads the database first.
        var id = change.Work.Connection;
        long number;
        lock (_ownershipGate)
        {
            number = _ownershipChanges[id] = _ownershipChanges.GetValueOrDefault(id) + 1;
            if (!change.Gained)
            {
                // The next node starts without the locks of this one; a camera that moves stops by the limit in its connector.
                _ptz.Forget(id);
                StopDriving(id);
            }

            if (!change.Gained || !Volatile.Read(ref _loaded))
            {
                if (_runtimes.TryGetValue(id, out var runtime))
                {
                    var set = runtime.SetOwnedAsync(change.Gained, handover: !change.Gained && change.Fence is not null);
                    if (!change.Gained)
                    {
                        _givenUp[id] = set;
                    }

                    Observe(set, id, change.Gained ? "gain" : "loss");
                }

                return;
            }
        }

        var takeover = TakeOverAsync(id, number);
        _takeovers[takeover] = 0;
        takeover.ContinueWith(t => _takeovers.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        Observe(takeover, id, "gain");
    }

    private void LogChanged(ConnectionId id, Connection connection, string action, ChangeContext ctx)
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            var actor = ctx.Actor?.Value.ToString("D") ?? ctx.Origin;
            IntegrationLog.ConnectionChanged(_logger, id.Value, connection.Name.Default, action, actor);
        }
    }

    /// <summary>Written as soon as it is stored: what follows can fail or take long, and the connection is on or off all the same.</summary>
    private void AuditEnabled(Connection saved, ChangeContext ctx) =>
        _acts?.Connection(saved.Enabled ? "integrations.connectionEnabled" : "integrations.connectionDisabled", saved.Id, ctx.Actor, ctx.Origin);

    private async Task<Result> SetEnabledAsync(ConnectionId id, bool enabled, ChangeContext ctx, CancellationToken ct)
    {
        ConnectionRuntime? target = null;
        var result = await WithConnectionAsync(id, async runtime =>
        {
            target = runtime;
            if (await UpgradingAsync(id, ct).ConfigureAwait(false) is { } busy)
            {
                return busy;
            }

            var current = runtime.Connection;
            if (current.Enabled != enabled)
            {
                var saved = await _repository.UpdateAsync(current with { Enabled = enabled }, current.Version, ct).ConfigureAwait(false);
                if (saved is null)
                {
                    return CommonErrors.VersionConflict(current.Version.ToString(System.Globalization.CultureInfo.InvariantCulture), "newer");
                }

                AuditEnabled(saved, ctx);
                await runtime.ReconfigureAsync(saved, restart: false).ConfigureAwait(false);
            }
            else if (enabled && runtime.Status.State == ConnectionState.Faulted)
            {
                // It was on already and is tried again.
                _acts?.Connection("integrations.connectionRestarted", id, ctx.Actor, ctx.Origin);
            }

            if (enabled)
            {
                await runtime.StartAsync().ConfigureAwait(false);
            }

            return Result.Success();
        }, ct).ConfigureAwait(false);

        DeclareConnections();

        // The stop is awaited outside the connection's lock: a stop takes up to the stop timeout.
        if (result.IsSuccess && !enabled && target is not null)
        {
            await target.StopAsync().WaitAsync(ct).ConfigureAwait(false);
        }

        return result;
    }

    private async Task<Result> WithConnectionAsync(ConnectionId id, Func<ConnectionRuntime, Task<Result>> action, CancellationToken ct)
    {
        await LoadAsync(ct).ConfigureAwait(false);
        var gate = _locks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_ownership.IsClustered)
            {
                await SyncLockedAsync(id, ct).ConfigureAwait(false);
            }

            return _runtimes.TryGetValue(id, out var runtime) ? await action(runtime).ConfigureAwait(false) : IntegrationErrors.ConnectionNotFoundError(id);
        }
        finally
        {
            gate.Release();
        }
    }

    private bool IsPackageActive(Connection connection) =>
        _packages.Get(connection.PackageId, connection.PackageVersion).TryGetValue(out var info, out _) && info.State == PackageState.Active;

    private Result<PackageInfo> ResolvePackage(PackageId id, SemVersion? version)
    {
        if (version is null)
        {
            return _packages.GetLatestActive(id);
        }

        if (!_packages.Get(id, version).TryGetValue(out var info, out var error))
        {
            return error;
        }

        return info.State == PackageState.Active ? info : IntegrationErrors.NotActive(id, version.ToString());
    }

    private ConnectionSettingsSchema? CheckConnector(PackageInfo package, string serverType, List<FieldError> fields)
    {
        if (package.Connectors.All(c => c.ServerType != serverType)
            || !_packages.GetSettingsSchema(package.Id, package.Version, serverType).TryGetValue(out var schema, out _))
        {
            fields.Add(FieldError.Create("/serverType", ErrorCode.FromTrusted(IntegrationErrors.ServerTypeUnknown), ("serverType", serverType)));
            return null;
        }

        return schema;
    }

    private static void CheckSettings(ConnectionSettingsSchema? schema, JsonElement settings, List<FieldError> fields)
    {
        if (schema is null)
        {
            return;
        }

        foreach (var error in new ParameterSchema(schema.Settings).Validate(settings))
        {
            fields.Add(error with { Path = "/settings" + error.Path });
        }
    }

    private static void CheckSecrets(ConnectionSettingsSchema? schema, IReadOnlyDictionary<string, string> values, bool creating, List<FieldError> fields)
    {
        if (schema is null)
        {
            return;
        }

        foreach (var field in values.Keys.Where(k => !schema.Secrets.Any(s => s.Matches(k))))
        {
            fields.Add(FieldError.Create("/secrets/" + field, ErrorCode.FromTrusted(IntegrationErrors.SecretUnknown)));
        }

        foreach (var field in schema.Secrets.Where(s => s.Required))
        {
            var given = values.TryGetValue(field.Id, out var value);
            if ((creating && (!given || string.IsNullOrEmpty(value))) || (!creating && given && string.IsNullOrEmpty(value)))
            {
                fields.Add(FieldError.Create("/secrets/" + field.Id, ErrorCode.FromTrusted(IntegrationErrors.SecretRequired)));
            }
        }
    }

    private void CheckLocation(LocationId location, List<FieldError> fields)
    {
        if (!_registry.GetLocation(location).IsSuccess)
        {
            fields.Add(FieldError.Create("/locationId", ErrorCode.FromTrusted(IntegrationErrors.LocationUnknown), ("locationId", location.Value.ToString("D"))));
        }
    }

    /// <summary>
    /// Where a connection of the package runs unless told otherwise (IHO §4): isolated when isolated hosts are available and the
    /// package recommends or requires isolation, or is signed with a development key (ADR-003); in-process otherwise.
    /// </summary>
    /// <summary>The host of a connection after an update: a host mode other than remote clears it.</summary>
    private static HostId? HostIdAfter(Connection current, ConnectionUpdate update) =>
        (update.HostMode ?? current.HostMode) == HostMode.Remote ? update.HostId ?? current.HostId : null;

    private HostMode DefaultHostMode(PackageInfo package) =>
        _host.Supports(HostMode.Isolated) && (package.SignedByDevelopmentKey || !string.Equals(package.Isolation, "inProcessAllowed", StringComparison.Ordinal))
            ? HostMode.Isolated
            : HostMode.InProcess;

    private Error? CheckHostMode(PackageInfo package, HostMode mode)
    {
        if (!_host.Supports(mode))
        {
            // Remote hosts arrive with T4.02; isolated hosts need the Hosting module.
            return IntegrationErrors.HostModeUnavailable(ConnectionColumns.HostModeText(mode));
        }

        return mode == HostMode.InProcess && string.Equals(package.Isolation, "isolatedRequired", StringComparison.Ordinal)
            ? Error.Create(ErrorKind.Validation, IntegrationErrors.ConnectionIsolationRequired, ("package", package.Id.Value))
            : null;
    }

    private async Task<Result<Dictionary<string, SecretId>>> StoreSecretsAsync(ConnectionId id, ConnectionSettingsSchema schema,
        IReadOnlyDictionary<string, string> values, CancellationToken ct)
    {
        var stored = new Dictionary<string, SecretId>(StringComparer.Ordinal);
        foreach (var (field, value) in values.Where(v => v.Value.Length > 0).OrderBy(v => v.Key, StringComparer.Ordinal))
        {
            var kind = schema.Secrets.FirstOrDefault(s => s.Matches(field))?.Kind;
            var bytes = Encoding.UTF8.GetBytes(value);
            Result<SecretId> created;
            try
            {
                created = await _vault.CreateAsync($"connection.{id.Value:D}.{field}", SecretKindOf(kind), SecretAccessor.OwnerOf(id), bytes, null, ct)
                    .ConfigureAwait(false);
            }
            finally
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
            }

            if (!created.TryGetValue(out var secretId, out var error))
            {
                await DeleteSecretsAsync(id, stored.Values).ConfigureAwait(false);
                return error;
            }

            stored[field] = secretId;
        }

        return stored;
    }

    private async Task<bool> DeleteSecretsAsync(ConnectionId id, IEnumerable<SecretId> secrets)
    {
        var all = true;
        foreach (var secret in secrets.ToList())
        {
            try
            {
                var deleted = await _vault.DeleteAsync(secret, SecretAccessor.OwnerOf(id), CancellationToken.None).ConfigureAwait(false);
                if (!deleted.IsSuccess && deleted.Error.Code.Value != "secrets.not_found")
                {
                    all = false;
                    var refused = secret.Value.ToString("D");
                    IntegrationLog.SecretUnavailable(_logger, id.Value, refused, deleted.Error.Code.Value);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                all = false;
                IntegrationLog.SecretUnavailable(_logger, id.Value, secret.Value.ToString("D"), ex.GetType().Name);
            }
        }

        return all;
    }

    private static SecretKind SecretKindOf(string? kind) => kind switch
    {
        "password" => SecretKind.Password,
        "apiKey" => SecretKind.ApiKey,
        "token" => SecretKind.Token,
        "certificate" => SecretKind.Certificate,
        "privateKey" => SecretKind.PrivateKey,
        _ => SecretKind.Generic,
    };

    private void OnPackageChanged(object? sender, PackageChangedEventArgs e)
    {
        if (e.Package.State != PackageState.Active)
        {
            foreach (var waiting in _runtimes.Values.Where(r => r.AwaitsPackage && r.Connection.PackageId == e.Package.Id && r.Connection.PackageVersion == e.Package.Version))
            {
                Observe(ReconcilePackageAsync(waiting), waiting.Connection.Id, "package changed");
            }

            return;
        }

        foreach (var runtime in _runtimes.Values.Where(r => r.Connection.PackageId == e.Package.Id && r.Connection.PackageVersion == e.Package.Version))
        {
            Observe(runtime.SetPackageAvailableAsync(true, "packageEnabled"), runtime.Connection.Id, "package enabled");
        }
    }

    /// <summary>
    /// A host went away or a backup connected: the connections that can fail over do so when it is due. A host is connected: the
    /// connections on it that wait because it was away start, one <c>Connections:StartStagger</c> apart as at start-up (IHO §9).
    /// </summary>
    private void OnHostChanged(HostInfo host)
    {
        foreach (var runtime in _runtimes.Values.Where(r => _host.FailoverDue(r.Connection) is not null))
        {
            runtime.CheckFailover();
        }

        if (host.State != HostState.Ready)
        {
            return;
        }

        var index = 0;
        foreach (var runtime in _runtimes.Values.Where(r => r.WaitsForHost && _host.ReadyHost(r.Connection) == host.Id)
            .OrderBy(r => r.Connection.Name.Default, StringComparer.Ordinal).ThenBy(r => r.Connection.Id.Value))
        {
            runtime.StartOnHostReturn(_options.StartStagger * index++);
        }
    }

    private void OnRegistryChanged(object? sender, RegistryChangedEventArgs e)
    {
        if (!e.Batch.Changes.Any(c => c is RegistryChange.UpsertDevice or RegistryChange.PatchDevice or RegistryChange.DeleteDevice
            or RegistryChange.UpsertServer or RegistryChange.DeleteServer))
        {
            return;
        }

        foreach (var runtime in _runtimes.Values)
        {
            runtime.RefreshDeviceMap();
        }
    }

    private void Watchdog()
    {
        try
        {
            foreach (var runtime in _runtimes.Values)
            {
                runtime.Check();
            }

            var now = _time.GetUtcNow();
            if (now - _lastPurge >= TimeSpan.FromDays(1))
            {
                _lastPurge = now;
                Observe(_repository.PurgeEventsAsync(now - EventRetention, _shutdown.Token), default, "purge events");
            }
        }
        catch (Exception ex)
        {
            IntegrationLog.WatchdogFailed(_logger, ex);
        }
    }

    private void Observe(Task task, ConnectionId id, string operation) =>
        task.ContinueWith(t => IntegrationLog.RuntimeOperationFailed(_logger, t.Exception!, id.Value, operation),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
}
