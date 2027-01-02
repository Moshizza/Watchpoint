using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal;
using Watchpoint.Integrations.Internal.Connections;
using Watchpoint.Integrations.Internal.Context;
using Watchpoint.Integrations.Internal.Hosting;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Integrations.Loading;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Testing;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Logging;
using Watchpoint.Testing.Time;
using ConnectorStatus = Watchpoint.Integration.Abstractions.Context.ConnectionStatus;
using KernelConnectionStatus = Watchpoint.Integrations.Contracts.ConnectionStatus;

namespace Watchpoint.Integrations.Tests.Support;

/// <summary>
/// A connection manager on fakes (packages, host, ingest, registry, vault, MOD, event log) and a <see cref="TestClock"/>.
/// Connector instances are <see cref="FakeConnector"/>s whose behaviour each test sets.
/// </summary>
internal sealed class ConnectionHarness : IAsyncDisposable
{
    public const string ServerType = "acme.server";
    public static readonly PackageId Package = PackageId.FromTrusted("vendor.acme");
    public static readonly SemVersion Version = new(1, 0, 0);

    private readonly LoggerFactory _loggers;
    private readonly ConcurrentDictionary<ConnectionId, List<ConnectionStatusChangedEventArgs>> _transitions = new();
    private readonly List<(ConnectionId Id, ConnectionState State, int Occurrence, TaskCompletionSource<KernelConnectionStatus> Done)> _waiters = [];
    private readonly Lock _lock = new();
    private ConnectionManager? _manager;

    public ConnectionHarness(Action<ConnectionsOptions>? configure = null)
    {
        _loggers = new LoggerFactory([Logs]);
        Options = new ConnectionsOptions { RestartJitter = 0 };
        configure?.Invoke(Options);
        Router = new InboundRouter(_loggers.CreateLogger<InboundRouter>());
        Udp = new UdpDispatcher(_loggers.CreateLogger<UdpDispatcher>());
        Meter = new ConnectorMeter();
    }

    public TestClock Clock { get; } = new();

    /// <summary>Gets or sets the random number of the restart jitter, asked while a fault is being handled.</summary>
    public Func<double> Random { get; set; } = () => 0.5;

    public LogCollector Logs { get; } = new();

    public ConnectionsOptions Options { get; }

    public FakePackages Packages { get; } = new();

    public FakeHost Host { get; } = new();

    public FakeIngest Ingest { get; } = new();

    public FakeRegistry Registry { get; } = new();

    public FakeVault Vault { get; init; } = new();

    public FakeTypes Types { get; } = new();

    public FakeEventLog EventLog { get; } = new();

    /// <summary>Gets the stored connections; two nodes of a cluster share them.</summary>
    public InMemoryConnectionRepository Repository { get; init; } = new();

    /// <summary>Gets what the manager reads and writes the connections with (default: <see cref="Repository"/>).</summary>
    public IConnectionRepository? Database { get; init; }

    public IConnectionAdmission? Admission { get; init; }

    public RecordingAuditSink Audit { get; } = new();

    /// <summary>Gets the audit without the creation of the connections, which the harness makes itself.</summary>
    public IReadOnlyList<AuditRecord> Acts => [.. Audit.Records.Where(r => r.Action.Value != "integrations.connectionCreated")];

    public IUpgradePolicy? Policy { get; init; }

    public InboundRouter Router { get; }

    public ConnectorMeter Meter { get; }

    public ConnectorContextFactory Contexts => new(Ingest, Registry, Vault, Router, Udp, Meter, Options, Clock, _loggers);

    public UdpDispatcher Udp { get; }

    public ConnectionManager Manager => _manager ??= Build();

    /// <summary>Gets the cluster ownership of the node (default: a single node owning everything).</summary>
    public IWorkOwnership? Ownership { get; init; }

    public ILogger Logger => _loggers.CreateLogger("test");

    public ILoggerFactory Loggers => _loggers;

    public static ChangeContext Ctx { get; } = new(null, "test");

    public static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    public NewConnection NewConnection(string name = "Acme", string settings = """{ "host": "acme.local", "port": 443 }""",
        IReadOnlyDictionary<string, string>? secrets = null, bool startNow = true, bool autoImport = true) =>
        new(LocalizedName.Of(name), Package, null, ServerType, Json(settings), secrets ?? new Dictionary<string, string> { ["password"] = "S3cret-value!" },
            Registry.Root, autoImport, startNow);

    public async Task<ConnectionId> CreateAsync(string name = "Acme", bool startNow = true, bool autoImport = true)
    {
        var created = await Manager.CreateAsync(NewConnection(name, startNow: startNow, autoImport: autoImport), Ctx, TestContext.Current.CancellationToken);
        return created.Value;
    }

    public async Task<ConnectionId> CreateIsolatedAsync() =>
        (await Manager.CreateAsync(NewConnection() with { HostMode = HostMode.Isolated }, Ctx, TestContext.Current.CancellationToken)).Value;

    /// <summary>Creates a connection and activates the manager; waits for <paramref name="state"/>.</summary>
    public async Task<ConnectionId> StartedAsync(ConnectionState state = ConnectionState.Connected, string name = "Acme")
    {
        var id = await CreateAsync(name);
        await Manager.ActivateAsync(TestContext.Current.CancellationToken);
        await WaitForAsync(id, state);
        return id;
    }

    public IReadOnlyList<ConnectionStatusChangedEventArgs> Transitions(ConnectionId id)
    {
        lock (_lock)
        {
            return _transitions.TryGetValue(id, out var list) ? [.. list] : [];
        }
    }

    /// <summary>Waits until the transitions of the connection so far are recorded.</summary>
    public Task RecordedAsync(ConnectionId id) => Manager.Runtime(id)!.RecordedAsync().WaitAsync(TestTimeouts.Default, TestContext.Current.CancellationToken);

    public IReadOnlyList<ConnectionState> States(ConnectionId id) => [.. Transitions(id).Select(t => t.Status.State)];

    /// <summary>Waits (bounded, real time) until the connection has recorded <paramref name="occurrence"/> transitions to <paramref name="state"/>.</summary>
    public Task<KernelConnectionStatus> WaitForAsync(ConnectionId id, ConnectionState state, int occurrence = 1)
    {
        TaskCompletionSource<KernelConnectionStatus> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            var seen = _transitions.TryGetValue(id, out var list) ? list.Where(t => t.Status.State == state).ToList() : [];
            if (seen.Count >= occurrence)
            {
                return Task.FromResult(seen[occurrence - 1].Status);
            }

            _waiters.Add((id, state, occurrence, done));
        }

        return done.Task.WaitAsync(TestTimeouts.Default, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Waits (bounded, real time) until every connection has done what it can do without the clock: its mailbox is empty, no
    /// start, stop or inventory is under way, and its upgrade has judged the newest state. A clock that moves before that
    /// ends calls that have not had their turn yet, and gives a busy machine other results than an idle one. A connection
    /// whose connector does not return from a call only has its mailbox emptied: that is what the test holds.
    /// </summary>
    public async Task SettledAsync()
    {
        string? busy = null;
        try
        {
            await Eventually.UntilAsync(async () => (busy = await BusyAsync()) is null, TestTimeouts.Default, null, TimeSpan.FromMilliseconds(1), TestContext.Current.CancellationToken);
        }
        catch (TestAssertionException ex)
        {
            throw new TestAssertionException($"The clock cannot move on: {busy}. A connector that blocks its thread on purpose sets {nameof(FakeConnector.Holding)}.", ex);
        }
    }

    private async Task<string?> BusyAsync()
    {
        foreach (var id in Manager.List().Select(c => c.Id))
        {
            if (Manager.Runtime(id) is not { } runtime)
            {
                continue;
            }

            // In this order: what ends has posted its result to the mailbox by then, and what the mailbox starts is seen after it.
            var working = runtime.Working;
            await RecordedAsync(id);
            if (!Host.Created.Any(c => c.Connection == id && c.Holding) && (working || runtime.Working || Manager.UpgradeWorking(id)))
            {
                return working || runtime.Working ? $"connection {id} is starting, stopping or reading its inventory" : $"the upgrade of connection {id} has not judged the newest state";
            }
        }

        return null;
    }

    /// <summary>Moves the clock by <paramref name="by"/> once everything before is done (<see cref="SettledAsync"/>).</summary>
    public async Task AdvanceAsync(TimeSpan by)
    {
        await SettledAsync();
        Clock.Advance(by);
    }

    /// <summary>Moves the clock to <paramref name="utc"/> once everything before is done (<see cref="SettledAsync"/>).</summary>
    public async Task AdvanceToAsync(DateTimeOffset utc)
    {
        await SettledAsync();
        Clock.AdvanceTo(utc);
    }

    /// <summary>
    /// Advances the clock by <paramref name="step"/> until <paramref name="condition"/> holds (bounded, real time); each step waits for the work of the
    /// one before, and the end for what the condition was only a part of (an upgrade is stored as rolled back before its connection runs the old version).
    /// </summary>
    public async Task AdvanceUntilAsync(Func<bool> condition, TimeSpan step, string because)
    {
        await Eventually.UntilAsync(async () =>
        {
            if (condition())
            {
                return true;
            }

            await SettledAsync();
            if (condition())
            {
                return true;
            }

            Clock.Advance(step);
            return condition();
        }, TestTimeouts.Default, because, TimeSpan.FromMilliseconds(5), TestContext.Current.CancellationToken);
        await SettledAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_manager is not null)
        {
            // Stop timeouts run on the test clock: keep it moving while the manager shuts down (bounded).
            var disposing = _manager.DisposeAsync().AsTask();
            await Eventually.UntilAsync(() =>
            {
                Clock.Advance(TimeSpan.FromSeconds(1));
                return disposing.IsCompleted;
            }, TimeSpan.FromSeconds(30), "the manager is disposed", TimeSpan.FromMilliseconds(5), CancellationToken.None);
            await disposing;
        }

        Meter.Dispose();
        _loggers.Dispose();
        Logs.Dispose();
    }

    private ConnectionManager Build()
    {
        var recorder = new ConnectionStateRecorder(Database ?? Repository, Ingest, Registry, Clock, _loggers.CreateLogger<ConnectionStateRecorder>(), EventLog, EventLog);
        var manager = new ConnectionManager(Database ?? Repository, Repository, Packages, Host, Vault, Registry, Registry, Admission ?? new AllowAllConnectionAdmission(), Contexts,
            new InventoryCoordinator(Registry, Types, _loggers.CreateLogger<InventoryCoordinator>()), recorder, Options, Clock,
            _loggers.CreateLogger<ConnectionManager>(), () => Random(), Ownership, Audit, Policy, Repository, Repository,
            registryCatchUp: Registry, acts: new IntegrationAudit(Clock, _loggers.CreateLogger<IntegrationAudit>(), Audit));
        manager.StatusChanged += (_, e) =>
        {
            List<TaskCompletionSource<KernelConnectionStatus>> done = [];
            lock (_lock)
            {
                var transitions = _transitions.GetOrAdd(e.Status.Id, _ => []);
                transitions.Add(e);
                var occurrences = transitions.Count(t => t.Status.State == e.Status.State);
                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_waiters[i].Id == e.Status.Id && _waiters[i].State == e.Status.State && _waiters[i].Occurrence <= occurrences)
                    {
                        done.Add(_waiters[i].Done);
                        _waiters.RemoveAt(i);
                    }
                }
            }

            done.ForEach(d => d.TrySetResult(e.Status));
        };
        return manager;
    }
}

/// <summary>A connector whose behaviour the test sets; by default it connects on start and stops at once.</summary>
internal class FakeConnector : IConnector, ICommandExecutor, Watchpoint.Integrations.Hosting.Contracts.IHostedInstance
{
    private static int _count;

    public event EventHandler<Watchpoint.Integrations.Hosting.Contracts.HostFaultedEventArgs>? HostFaulted;

    /// <summary>Plays the host of an isolated instance reporting that it cannot run it (crash loop).</summary>
    public void RaiseHostFaulted(string code) => HostFaulted?.Invoke(this, new Watchpoint.Integrations.Hosting.Contracts.HostFaultedEventArgs(code));

    public event EventHandler<Watchpoint.Integrations.Hosting.Contracts.PredecessorCheckedEventArgs>? PredecessorChecked;

    public event EventHandler<Watchpoint.Integrations.Hosting.Contracts.HostRestartExpectedEventArgs>? HostRestartExpected;

    /// <summary>Plays the node letting the remote host restart itself (<see cref="TimeSpan.Zero"/>: it will not after all).</summary>
    public void RaiseHostRestartExpected(TimeSpan within) => HostRestartExpected?.Invoke(this, new Watchpoint.Integrations.Hosting.Contracts.HostRestartExpectedEventArgs(within));

    /// <summary>Plays the remote host saying what became of an earlier instance of the connection.</summary>
    public void RaisePredecessorChecked(bool mayRun) => PredecessorChecked?.Invoke(this, new Watchpoint.Integrations.Hosting.Contracts.PredecessorCheckedEventArgs(mayRun));

    public bool IsHostUnreachable { get; set; }

    /// <summary>Gets what the runtime told the instance's host about the protocol trace, in order.</summary>
    public ConcurrentQueue<DateTimeOffset?> Traces { get; } = new();

    public void SetProtocolTrace(DateTimeOffset? until) => Traces.Enqueue(until);

    /// <summary>Gets or sets what ending the instance by force answers (default: it is gone).</summary>
    public Func<FakeConnector, Task<bool>> OnAbandon { get; set; } = _ => Task.FromResult(true);

    public int AbandonCalls;

    public Task<bool> AbandonAsync()
    {
        Interlocked.Increment(ref AbandonCalls);
        return Observed(OnAbandon(this));
    }

    public FakeConnector() => Number = Interlocked.Increment(ref _count);

    /// <summary>Gets or sets the connection this instance was created for.</summary>
    public ConnectionId? Connection { get; set; }

    private readonly ConcurrentQueue<Task> _calls = new();
    private volatile bool _holding;

    /// <summary>
    /// Gets or sets a value indicating whether the test holds this instance in a call: the call has returned a task that is not
    /// complete. A test whose connector blocks the thread instead sets it.
    /// </summary>
    public bool Holding
    {
        get => _holding || _calls.Any(c => !c.IsCompleted);
        set => _holding = value;
    }

    private Task<T> Observed<T>(Task<T> call)
    {
        _calls.Enqueue(call);
        return call;
    }

    private ValueTask Observed(ValueTask call)
    {
        if (call.IsCompleted)
        {
            return call;
        }

        return new(Observed(Finished(call)));

        static async Task<bool> Finished(ValueTask call)
        {
            await call;
            return true;
        }
    }

    private ValueTask<T> Observed<T>(ValueTask<T> call) => call.IsCompleted ? call : new(Observed(call.AsTask()));

    public int Number { get; }

    public IConnectorContext Context { get; private set; } = null!;

    public Func<FakeConnector, ValueTask<Result>> OnInitialize { get; set; } = _ => ValueTask.FromResult(Result.Success());

    public Func<FakeConnector, CancellationToken, ValueTask> OnStart { get; set; } = (c, _) =>
    {
        c.Context.Health.Report(ConnectorStatus.Connected);
        return ValueTask.CompletedTask;
    };

    public Func<FakeConnector, CancellationToken, ValueTask> OnStop { get; set; } = (_, _) => ValueTask.CompletedTask;

    public Func<FakeConnector, CancellationToken, ValueTask<InventorySnapshot>> OnDescribe { get; set; } = (_, _) => ValueTask.FromResult(Inventory());

    public Func<ConnectorCommand, CancellationToken, ValueTask<ConnectorCommandResult>> OnExecute { get; set; } =
        (_, _) => ValueTask.FromResult(ConnectorCommandResult.Succeeded());

    public int StopCalls;

    public int DescribeCalls;

    public bool Disposed { get; private set; }

    public static InventorySnapshot Inventory(bool complete = true, string deviceType = "ac.door") => new(
        [new InventoryServerItem("root", null, "acme.server", "1.0.0", "Acme", new Dictionary<string, WpValue>())],
        [new InventoryDeviceItem("d1", "root", null, deviceType, "1.0", "Door 1", new Dictionary<string, WpValue>(), [], [])],
        complete);

    public ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct)
    {
        Context = context;
        return Observed(OnInitialize(this));
    }

    public ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct) => ValueTask.FromResult(ConnectionTestResult.Succeeded());

    public ValueTask StartAsync(CancellationToken ct) => Observed(OnStart(this, ct));

    public ValueTask StopAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref StopCalls);
        return Observed(OnStop(this, ct));
    }

    public ValueTask<InventorySnapshot> DescribeAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref DescribeCalls);
        return Observed(OnDescribe(this, ct));
    }

    public ValueTask<ConnectorCommandResult> ExecuteAsync(ConnectorCommand command, CancellationToken ct) => Observed(OnExecute(command, ct));

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}

/// <summary>Creates <see cref="FakeConnector"/>s; <see cref="Configure"/> sets up each new instance.</summary>
internal sealed class FakeHost : IConnectionHost
{
    private readonly List<FakeConnector> _created = [];

    public Action<FakeConnector> Configure { get; set; } = _ => { };

    public Func<FakeConnector> Factory { get; set; } = () => new FakeConnector();

    /// <summary>Gets or sets what sets up a new instance by the connection it is for (after <see cref="Configure"/>).</summary>
    public Action<FakeConnector, Connection> ConfigureFor { get; set; } = (_, _) => { };

    public IReadOnlySet<string> Permissions { get; set; } = new HashSet<string>();

    public Watchpoint.Model.Documents.ConnectorLimitsDoc? Limits { get; set; }

    public HostMode Mode => HostMode.InProcess;

    /// <summary>Gets the host modes this fake serves (in-process only unless a test adds isolated).</summary>
    public HashSet<HostMode> Modes { get; } = [HostMode.InProcess];

    public bool Supports(HostMode mode) => Modes.Contains(mode);

    public int Released;

    /// <summary>Gets, for each instance created, whether it was asked to run in a process of its own.</summary>
    public ConcurrentQueue<bool> OwnProcess { get; } = new();

    public Result<HostedConnector> Create(Connection connection, bool ownProcess)
    {
        OwnProcess.Enqueue(ownProcess);
        return Create(connection);
    }

    public IReadOnlyList<FakeConnector> Created
    {
        get
        {
            lock (_created)
            {
                return [.. _created];
            }
        }
    }

    public List<Connection> Connections { get; } = [];

    public event Action<HostInfo>? HostChanged;

    /// <summary>Gets or sets what <see cref="IConnectionHost.FailoverDue"/> answers (default: no failover).</summary>
    public Func<TimeSpan?> Due { get; set; } = () => null;

    public TimeSpan? FailoverDue(Connection connection) => Due();

    /// <summary>Gets or sets what <see cref="IConnectionHost.ReadyHost"/> answers (default: no connected remote host).</summary>
    public Func<Connection, HostId?> Ready { get; set; } = _ => null;

    public HostId? ReadyHost(Connection connection) => Ready(connection);

    /// <summary>Raises <see cref="HostChanged"/> for a connected host.</summary>
    public void RaiseHostReady(HostId host) => HostChanged?.Invoke(new HostInfo(host, HostKind.Remote, LocalizedName.Of("host"),
        Watchpoint.Integrations.Hosting.Contracts.HostState.Ready, null, null, null, null, null, [], null, null, null, true));

    /// <summary>Raises <see cref="HostChanged"/>.</summary>
    public void RaiseHostChanged() => HostChanged?.Invoke(new HostInfo(HostId.From(Guid.CreateVersion7()), HostKind.Remote, LocalizedName.Of("host"),
        Watchpoint.Integrations.Hosting.Contracts.HostState.Ready, null, null, null, null, null, [], null, null, null, true));

    /// <summary>Gets or sets a factory of other connectors than <see cref="FakeConnector"/> (not listed in <see cref="Created"/>).</summary>
    public Func<IConnector>? OtherFactory { get; set; }

    public Result<HostedConnector> Create(Connection connection)
    {
        if (OtherFactory is { } other)
        {
            return new HostedConnector(other(), Permissions, new Release(() => Interlocked.Increment(ref Released))) { Limits = Limits };
        }

        var connector = Factory();
        connector.Connection = connection.Id;
        Configure(connector);
        ConfigureFor(connector, connection);
        lock (_created)
        {
            _created.Add(connector);
            Connections.Add(connection);
        }

        return new HostedConnector(connector, Permissions, new Release(() => Interlocked.Increment(ref Released))) { Limits = Limits };
    }

    private sealed class Release(Action release) : IDisposable
    {
        public void Dispose() => release();
    }
}

/// <summary>One active package <c>vendor.acme@1.0.0</c> with server type <c>acme.server</c> (settings host/port, secret password required, token optional).</summary>
internal sealed class FakePackages : IPackageCatalog
{
    public string Isolation { get; set; } = "inProcessAllowed";

    public bool SignedByDevelopmentKey { get; set; }

    public PackageState State { get; set; } = PackageState.Active;

    public IReadOnlyList<ConnectorDiagnosticAction> Actions { get; set; } = [];

    /// <summary>Gets or sets the settings schema of a real connector run by the harness; <see langword="null"/>: <see cref="Schema"/>.</summary>
    public ConnectionSettingsSchema? SettingsSchema { get; set; }

    public event EventHandler<PackageChangedEventArgs>? Changed;

    public PackageInfo Info => new(ConnectionHarness.Package, ConnectionHarness.Version, State, "Acme", "generic", PackageInfo.UserSource, null,
        [new ConnectorInfo(ConnectionHarness.ServerType, [], "*", false) { DiagnosticActions = Actions }], new LicenceRequirement("included", null), ["linux-x64"], Isolation, [], SignedByDevelopmentKey,
        DateTimeOffset.UnixEpoch);

    public static ConnectionSettingsSchema Schema { get; } = new(ConnectionHarness.ServerType, ConnectionHarness.Json("""
        {
          "type": "object",
          "properties": {
            "host": { "type": "string" },
            "port": { "type": "integer", "minimum": 1, "maximum": 65535, "default": 443 },
            "allowInsecureHttp": { "type": "boolean" },
            "inboundTcp": { "type": "boolean" },
            "maxConcurrency": { "type": "integer" }
          }
        }
        """), [new SecretFieldSchema("password", "password", true), new SecretFieldSchema("token", "token", false),
            new SecretFieldSchema("community", "password", false, Pattern: true)], null);

    public IReadOnlyList<PackageInfo> List() => [Info, .. Others.Select(o => Info with { Version = o.Key, State = o.Value.State, Isolation = o.Value.Isolation })];

    /// <summary>Gets or sets what happens when a question about a version was answered: between it and the next one.</summary>
    public Action<SemVersion>? Answered { get; set; }

    public Result<PackageInfo> Get(PackageId id, SemVersion version) => Answer<Result<PackageInfo>>(version,
        id != ConnectionHarness.Package ? IntegrationErrors.NotFound(id, version.ToString())
        : version == ConnectionHarness.Version ? Info
        : Others.TryGetValue(version, out var other) ? Info with { Version = version, State = other.State, Isolation = other.Isolation }
        : IntegrationErrors.NotFound(id, version.ToString()));

    public Result<PackageInfo> GetLatestActive(PackageId id) => id == ConnectionHarness.Package && State == PackageState.Active ? Info : IntegrationErrors.NotFound(id);

    public Task<Result<PackageInfo>> InstallAsync(Stream wpkg, string fileName, UserId actor, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> SetEnabledAsync(PackageId id, SemVersion version, bool enabled, UserId actor, CancellationToken ct) => throw new NotSupportedException();

    public Result<ConnectionSettingsSchema> GetSettingsSchema(PackageId id, SemVersion version, string serverType) =>
        serverType != ConnectionHarness.ServerType ? IntegrationErrors.NotFound(id, version.ToString())
        : Others.TryGetValue(version, out var other) && other.Schema is { } schema ? schema
        : SettingsSchema ?? Schema;

    /// <summary>Gets the other versions of the package the harness knows, by version.</summary>
    public Dictionary<SemVersion, OtherVersion> Others { get; } = [];

    public Result<IReadOnlyList<SettingsMigrationDoc>> GetSettingsMigrations(PackageId id, SemVersion version, string serverType) =>
        Result.Success<IReadOnlyList<SettingsMigrationDoc>>(Others.TryGetValue(version, out var other) ? other.Migrations : []);

    /// <summary>Why the package is not usable, when its state is not Active.</summary>
    public PackageAbsence? Absence { get; set; }

    public PackageAbsence? WhyNotActive(PackageId id, SemVersion version) => Answer(version,
        version == ConnectionHarness.Version ? Absence : Others.TryGetValue(version, out var other) ? other.Absence : new PackageAbsence(PackageAbsence.Missing));

    private T Answer<T>(SemVersion version, T answer)
    {
        Answered?.Invoke(version);
        return answer;
    }

    public void RaiseChanged(PackageState? previous) => Changed?.Invoke(this, new PackageChangedEventArgs(Info, previous));
}

/// <summary>Another version of the fake package.</summary>
internal sealed record OtherVersion(ConnectionSettingsSchema? Schema = null, PackageState State = PackageState.Active, string Isolation = "inProcessAllowed", PackageAbsence? Absence = null)
{
    public IReadOnlyList<SettingsMigrationDoc> Migrations { get; init; } = [];
}

/// <summary>Records the batches; <see cref="Gate"/> stalls every call until set.</summary>
internal sealed class FakeIngest : IObservationIngest
{
    private readonly List<IReadOnlyList<Observation>> _batches = [];

    public TaskCompletionSource? Gate { get; set; }

    /// <summary>Holds call number n (1-based) until the returned task completes.</summary>
    public Func<int, Task>? Hold { get; set; }

    /// <summary>Holds a batch until the returned task completes.</summary>
    public Func<IReadOnlyList<Observation>, Task?>? HoldBatch { get; set; }

    public Func<IReadOnlyList<Observation>, IngestResult>? Result { get; set; }

    public int Calls;

    public IReadOnlyList<IReadOnlyList<Observation>> Batches
    {
        get
        {
            lock (_batches)
            {
                return [.. _batches];
            }
        }
    }

    public IReadOnlyList<Observation> All => [.. Batches.SelectMany(b => b)];

    public async ValueTask<IngestResult> IngestAsync(IReadOnlyList<Observation> batch, CancellationToken ct)
    {
        var call = Interlocked.Increment(ref Calls);
        lock (_batches)
        {
            _batches.Add([.. batch]);
        }

        if (Gate is { } gate)
        {
            await gate.Task.WaitAsync(ct);
        }

        if (Hold?.Invoke(call) is { } hold)
        {
            await hold.WaitAsync(ct);
        }

        if (HoldBatch?.Invoke(batch) is { } held)
        {
            await held.WaitAsync(ct);
        }

        return Result?.Invoke(batch) ?? new IngestResult(batch.Count, 0, 0, []);
    }
}

/// <summary>A registry with one root location, servers and devices set by the test, and a recording reconciler.</summary>
internal sealed class FakeRegistry : IRegistryReader, IRegistryWriter, IRegistryTransactionalWriter, IInventoryReconciler, IRegistryCatchUp
{
    /// <summary>How often it was brought to the state of the database.</summary>
    public int CaughtUp { get; private set; }

    public bool HasOtherNodes => false;

    public Task CatchUpAsync(CancellationToken ct)
    {
        CaughtUp++;
        return Task.CompletedTask;
    }

    private readonly Lock _lock = new();
    private readonly List<Server> _servers = [];
    private readonly List<Device> _devices = [];

    public LocationId Root { get; } = LocationId.New();

    public List<(ConnectionId Connection, InventoryReport Report, ReconcileOptions Options)> Reconciled { get; } = [];

    public List<RegistryChangeBatch> Applied { get; } = [];

    /// <summary>Called by the reconciler fake (e.g. to import devices).</summary>
    public Action<ConnectionId, InventoryReport>? OnReconcile { get; set; }

    /// <summary>What the reconciler fake does before it answers, with the caller's token (e.g. a long import).</summary>
    public Func<InventoryReport, CancellationToken, Task<Error?>>? Reconciling { get; set; }

    /// <summary>What a reconciliation that succeeds left out.</summary>
    public InventoryLeftOut? LeftOut { get; set; }

    /// <summary>Called after a query of the devices has read them, before it returns (e.g. to hold a slow reader).</summary>
    public Action? OnQueried { get; set; }

    public long Revision => 1;

    public Site Site => new(SiteId.New(), LocalizedName.Of("Site"), "UTC", 1);

    public event EventHandler<RegistryChangedEventArgs>? Changed;

    public Server AddServer(ConnectionId connection, string nativeId, ServerId? parent = null)
    {
        var server = new Server(ServerId.New(), new TypeRef(TypeId.FromTrusted("acme.server"), new SemVersion(1, 0, 0)), connection, parent, nativeId, null,
            nativeId, Root, [], new Dictionary<string, WpValue>(), true, false, 1);
        lock (_lock)
        {
            _servers.Add(server);
        }

        return server;
    }

    public Device AddDevice(Server server, string nativeId, bool enabled = true, bool orphaned = false, DeviceId? id = null)
    {
        var device = new Device(id ?? DeviceId.New(), new TypeRef(TypeId.FromTrusted("ac.door"), new SemVersion(1, 0, 0)), server.Id, null, nativeId, null, nativeId,
            Root, [], new Dictionary<string, WpValue>(), new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(), null, enabled, false, orphaned,
            DateTimeOffset.UnixEpoch, 1);
        lock (_lock)
        {
            _devices.Add(device);
        }

        return device;
    }

    /// <summary>Somebody switches a device on or off and saves.</summary>
    public void SwitchDevice(Device device, bool enabled)
    {
        var next = device with { Enabled = enabled };
        lock (_lock)
        {
            _devices[_devices.FindIndex(d => d.Id == device.Id)] = next;
        }

        RaiseDevicesChanged(next);
    }

    public void RaiseDevicesChanged(Device device) =>
        Changed?.Invoke(this, new RegistryChangedEventArgs(new RegistryChangeBatch([new RegistryChange.UpsertDevice(device)]), new ChangeContext(null, "test")));

    public Result<Location> GetLocation(LocationId id) =>
        id == Root ? new Location(Root, null, LocalizedName.Of("Root"), LocationKind.Site, "/r/", 0, null, null, null, 0, 1) : CommonErrors.NotFound("location", id);

    public IReadOnlyList<Location> GetLocationTree() => [GetLocation(Root).Value];

    public IReadOnlyList<Server> GetServersOfConnection(ConnectionId connection)
    {
        lock (_lock)
        {
            return [.. _servers.Where(s => s.ConnectionId == connection)];
        }
    }

    public Page<Device> QueryDevices(DeviceQuery query, PageRequest page)
    {
        Page<Device> found;
        lock (_lock)
        {
            found = new Page<Device>([.. _devices.Where(d => query.Servers is null || query.Servers.Contains(d.ServerId))], null);
        }

        OnQueried?.Invoke();
        return found;
    }

    public Task<Result> ApplyAsync(RegistryChangeBatch batch, ChangeContext context, CancellationToken ct = default)
    {
        lock (_lock)
        {
            Applied.Add(batch);
        }

        return Task.FromResult(Result.Success());
    }

    /// <summary>Called when a batch is prepared in the caller's transaction, before it is checked (e.g. another writer); an error refuses it.</summary>
    public Func<RegistryChangeBatch, Error?>? OnPrepare { get; set; }

    /// <summary>Gets how many prepared batches still hold the registry.</summary>
    public int Held { get; private set; }

    public Task<Result<IPreparedRegistryBatch>> PrepareAsync(RegistryChangeBatch batch, ChangeContext context, System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction transaction, CancellationToken ct)
    {
        if (OnPrepare?.Invoke(batch) is { } refused)
        {
            return Task.FromResult<Result<IPreparedRegistryBatch>>(refused);
        }

        var gone = batch.Changes.Cast<RegistryChange.DeleteServer>().Select(c => c.Id).ToHashSet();
        var staged = new FakeRegistry();
        lock (_lock)
        {
            staged._servers.AddRange(_servers.Where(s => !gone.Contains(s.Id)));
            staged._devices.AddRange(_devices.Where(d => !gone.Contains(d.ServerId)));
            Held++;
        }

        return Task.FromResult(Result.Success<IPreparedRegistryBatch>(new PreparedBatch(this, staged, batch)));
    }

    /// <summary>Called when the servers of a connection are counted in the caller's transaction, before that (e.g. another writer).</summary>
    public Action? OnCount { get; set; }

    public Task<Result<ConnectionContents>> CountOfConnectionAsync(ConnectionId id, System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction,
        CancellationToken ct)
    {
        OnCount?.Invoke();
        var servers = GetServersOfConnection(id).Select(s => s.Id).ToList();
        lock (_lock)
        {
            return Task.FromResult<Result<ConnectionContents>>(new ConnectionContents(servers.Count, _devices.Count(d => servers.Contains(d.ServerId))));
        }
    }

    /// <summary>Gets the connections whose discovered devices were deleted.</summary>
    public List<ConnectionId> DiscoveredDeleted { get; } = [];

    public Task<Result> DeleteDiscoveredAsync(ConnectionId id, System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction, CancellationToken ct)
    {
        DiscoveredDeleted.Add(id);
        return Task.FromResult(Result.Success());
    }

    private sealed class PreparedBatch(FakeRegistry owner, FakeRegistry staged, RegistryChangeBatch batch) : IPreparedRegistryBatch
    {
        public IRegistryReader Staged => staged;

        public void Complete()
        {
            lock (owner._lock)
            {
                owner._servers.Clear();
                owner._servers.AddRange(staged._servers);
                owner._devices.Clear();
                owner._devices.AddRange(staged._devices);
                owner.Applied.Add(batch);
                owner.Held--;
            }
        }

        public void Abort()
        {
            lock (owner._lock)
            {
                owner.Held--;
            }
        }
    }

    public async Task<Result<ReconciliationResult>> ReconcileAsync(ConnectionId connection, InventoryReport report, ReconcileOptions options, CancellationToken ct = default)
    {
        lock (_lock)
        {
            Reconciled.Add((connection, report, options));
        }

        OnReconcile?.Invoke(connection, report);
        if (Reconciling is { } work && await work(report, ct) is { } refused)
        {
            return refused;
        }

        return new ReconciliationResult(0, 0, 0, 0, report.Devices.Count, options.AutoImportNew ? report.Devices.Count : 0, []) { LeftOut = LeftOut };
    }

    public IReadOnlyList<(ConnectionId Connection, InventoryReport Report, ReconcileOptions Options)> ReconciledSnapshot()
    {
        lock (_lock)
        {
            return [.. Reconciled];
        }
    }

    public Task<IReadOnlyList<DiscoveredItem>> GetDiscoveredAsync(ConnectionId connection, DiscoveredStatus? status = null, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyDictionary<DiscoveredStatus, int>> CountDiscoveredAsync(ConnectionId connection, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<Result<ImportOutcome>> ImportAsync(ConnectionId connection, ImportRequest request, ChangeContext ctx, IRegistryQuickEditRouter? publish, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<Result> SetIgnoredAsync(ConnectionId connection, IReadOnlyList<string> nativeIds, bool ignored, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public IReadOnlyList<Location> GetAncestors(LocationId id) => throw new NotSupportedException();

    public Result<Server> GetServer(ServerId id) => throw new NotSupportedException();

    public Result<Device> GetDevice(DeviceId id) => throw new NotSupportedException();

    public Result<Device> FindDeviceByNativeId(ServerId server, string nativeId)
    {
        lock (_lock)
        {
            return _devices.Find(d => d.ServerId == server && d.NativeId == nativeId) is { } found ? found : RegistryErrors.DeviceNotFound(nativeId);
        }
    }

    public IReadOnlyList<Device> GetChildren(DeviceId parent) => throw new NotSupportedException();

    public IReadOnlyList<DeviceLink> GetLinks(DeviceId device, LinkKind? kind = null, LinkDirection direction = LinkDirection.Both) => throw new NotSupportedException();

    public Result<DeviceLink> GetLink(LinkId id) => throw new NotSupportedException();

    public Page<Server> QueryServers(ServerQuery query, PageRequest page) => throw new NotSupportedException();

    public IReadOnlyList<Tag> GetTags() => [];

    public IReadOnlyList<TagFamily> GetTagFamilies() => [];

    public IReadOnlyList<CustomFieldDefinition> GetCustomFields(CustomFieldTarget target) => [];

    public DeviceEnrichment GetEnrichment(DeviceId id) => throw new NotSupportedException();
}

/// <summary>A vault in memory that records every call with its owner and purpose.</summary>
internal sealed class FakeVault : ISecretVault
{
    private readonly ConcurrentDictionary<SecretId, (SecretOwner Owner, byte[] Value)> _secrets = new();

    public ConcurrentQueue<(string Action, SecretId Id, SecretOwner Owner, string? Purpose)> Calls { get; } = new();

    public int Count => _secrets.Count;

    /// <summary>Gets or sets a value indicating whether deleting a secret fails.</summary>
    public bool FailDeletes { get; set; }

    public Task<Result<SecretId>> CreateAsync(string name, SecretKind kind, SecretOwner owner, ReadOnlyMemory<byte> value, DateTimeOffset? expiresAt, CancellationToken ct)
    {
        var id = SecretId.New();
        _secrets[id] = (owner, value.ToArray());
        Calls.Enqueue(("create", id, owner, null));
        return Task.FromResult<Result<SecretId>>(id);
    }

    public Task<Result<SecretValue>> ReadAsync(SecretId id, SecretOwner caller, string purpose, CancellationToken ct)
    {
        Calls.Enqueue(("read", id, caller, purpose));
        return Task.FromResult(_secrets.TryGetValue(id, out var secret) && secret.Owner == caller
            ? (Result<SecretValue>)SecretValue.Copy(secret.Value)
            : SecretsErrors.AccessDenied(id));
    }

    public Task<Result> DeleteAsync(SecretId id, SecretOwner caller, CancellationToken ct)
    {
        Calls.Enqueue(("delete", id, caller, null));
        if (FailDeletes)
        {
            throw new InvalidOperationException("The vault is away.");
        }

        _secrets.TryRemove(id, out _);
        return Task.FromResult(Result.Success());
    }

    public Task<Result> ReplaceAsync(SecretId id, SecretOwner caller, ReadOnlyMemory<byte> value, DateTimeOffset? expiresAt, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<Result<SecretMetadata>> GetMetadataAsync(SecretId id, CancellationToken ct) => throw new NotSupportedException();

    public Task<IReadOnlyList<SecretMetadata>> ListAsync(SecretOwner? owner, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<int>> RewrapAllAsync(CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>MOD with the types <c>acme.server@1.0.0</c> (server) and <c>ac.door@1.2.0</c> (device).</summary>
internal sealed class FakeTypes : ITypeCatalog
{
    private readonly Dictionary<TypeRef, DeviceTypeDefinition> _types = new()
    {
        [Ref("acme.server", 1, 0, 0)] = Definition(Ref("acme.server", 1, 0, 0), TypeRole.Server),
        [Ref("ac.door", 1, 2, 0)] = Definition(Ref("ac.door", 1, 2, 0), TypeRole.Device),
    };

    public long Revision => 1;

    public event EventHandler<CatalogChangedEventArgs>? Changed;

    public static TypeRef Ref(string id, int major, int minor, int patch) => new(TypeId.FromTrusted(id), new SemVersion(major, minor, patch));

    public Result<DeviceTypeDefinition> Get(TypeRef type) => _types.TryGetValue(type, out var d) ? d : CommonErrors.NotFound("type", type);

    public Result<DeviceTypeDefinition> GetLatest(TypeId id, int major) =>
        _types.Values.Where(t => t.Ref.Id == id && t.Ref.Version.Major == major).MaxBy(t => t.Ref.Version) is { } d ? d : CommonErrors.NotFound("type", id);

    public IReadOnlyList<DeviceTypeDefinition> List(TypeQuery query) => [.. _types.Values];

    public Result<CapabilityDefinition> GetCapability(CapabilityId id, SemVersion version) => throw new NotSupportedException();

    public Task<Result<CatalogChange>> RegisterPackageAsync(PackageId package, SemVersion packageVersion, PackageTypeDocuments documents, CancellationToken ct)
    {
        Changed?.Invoke(this, new CatalogChangedEventArgs(new CatalogChange([], []), 1));
        throw new NotSupportedException();
    }

    public Task<Result> UnregisterPackageAsync(PackageId package, SemVersion packageVersion, CancellationToken ct) => throw new NotSupportedException();

    private static DeviceTypeDefinition Definition(TypeRef type, TypeRole role) => new()
    {
        Ref = type,
        Role = role,
        Category = Category.Generic,
        Source = "test",
        Lineage = [type],
        Capabilities = new Dictionary<CapabilityId, CapabilityUseDefinition>(),
        Properties = new Dictionary<PropertyPath, PropertyDefinition>(),
        Commands = new Dictionary<CommandPath, CommandDefinition>(),
        Events = new Dictionary<EventPath, EventDefinition>(),
        Attributes = new ParameterSchema(ConnectionHarness.Json("""{ "type": "object", "properties": {} }""")),
        AllowedChildTypes = [],
        LicenceClass = LicenceClass.Full,
        Display = new TypeDisplay("icon", "symbol", "state"),
        StateOverrides = [],
        DefaultAlarmRules = [],
        DefaultLinks = [],
    };
}

/// <summary>The event log: records the global appends and the registered kinds.</summary>
internal sealed class FakeEventLog : IEventLogWriter, ILogRecordTypeRegistry
{
    private readonly ConcurrentDictionary<string, int> _kinds = new();

    public ConcurrentQueue<(LogStream Stream, LogEnvelope Record)> Appended { get; } = new();

    public ValueTask<IReadOnlyList<long>> AppendAsync(IReadOnlyList<LogEnvelope> records, CancellationToken ct) => throw new NotSupportedException();

    public ValueTask<long> AppendGlobalAsync(LogStream stream, LogEnvelope record, CancellationToken ct)
    {
        Appended.Enqueue((stream, record));
        return ValueTask.FromResult((long)Appended.Count);
    }

    public void Register<TBody>(string kind, int schemaVersion, JsonTypeInfo<TBody> typeInfo)
    {
        _kinds[kind] = schemaVersion;
        _typeInfos[kind] = typeInfo;
    }

    public bool TryGetSchemaVersion(string kind, out int schemaVersion) => _kinds.TryGetValue(kind, out schemaVersion);

    public bool CanRead(LogRecord record) => true;

    public JsonElement SerializeBody<TBody>(string kind, TBody body) => JsonSerializer.SerializeToElement(body, (JsonTypeInfo<TBody>)_typeInfos[kind]);

    public TBody DeserializeBody<TBody>(string kind, JsonElement body) => body.Deserialize((JsonTypeInfo<TBody>)_typeInfos[kind])!;

    private readonly ConcurrentDictionary<string, JsonTypeInfo> _typeInfos = new();
}

/// <summary>By hand, for the tests to which it does not matter by whose.</summary>
internal static class ManagerCalls
{
    public static Task<Result> StartAsync(this ConnectionManager manager, ConnectionId id, CancellationToken ct) => manager.StartAsync(id, ConnectionHarness.Ctx, ct);

    public static Task<Result> StopAsync(this ConnectionManager manager, ConnectionId id, CancellationToken ct) => manager.StopAsync(id, ConnectionHarness.Ctx, ct);

    public static Task<Result> RestartAsync(this ConnectionManager manager, ConnectionId id, CancellationToken ct) => manager.RestartAsync(id, ConnectionHarness.Ctx, ct);
}
