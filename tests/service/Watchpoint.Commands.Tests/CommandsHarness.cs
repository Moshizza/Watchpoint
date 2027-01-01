using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Watchpoint.Audit.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal;
using Watchpoint.Commands.Internal.Dispatch;
using Watchpoint.Commands.Internal.Groups;
using Watchpoint.Commands.Internal.Verification;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Model;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Testing.Logging;
using Xunit;

namespace Watchpoint.Commands.Tests;

/// <summary>
/// The command service and its subscriber on fakes: registry, type catalogue (a hand-built door type), a deny-by-default
/// authorizer, step-up and connections, and a partition runner that serialises work per partition, appends emitted
/// records to an in-memory log and hands them to the processor — the order the pipeline guarantees (PIP §7.3).
/// The value validator and the record kind registry are the real ones of the Model and Pipeline modules.
/// </summary>
internal sealed class CommandsHarness : IDisposable, IAsyncDisposable
{
    public static readonly CommandPath Open = CommandPath.FromTrusted("openable.open");
    public static readonly CommandPath UnlockFor = CommandPath.FromTrusted("openable.unlockFor");
    public static readonly CommandPath Reset = CommandPath.FromTrusted("maintenance.reset");
    public static readonly CommandPath Lockdown = CommandPath.FromTrusted("lockdown.engage");
    public static readonly CommandPath TamperTest = CommandPath.FromTrusted("tamper.test");
    public static readonly PropertyPath Position = PropertyPath.FromTrusted("doorPosition.position");

    private static readonly Lazy<(IValueValidator Values, ILogRecordTypeRegistry Records)> _shared = new(Load);
    private readonly ILoggerFactory _loggerFactory;
    private int _groupsRead;

    public CommandsHarness(Action<CommandsOptions>? configure = null, ICommandAuthorizer? authorizer = null, bool dispatch = false,
        IWorkOwnership? ownership = null, FakeSys? sys = null, int auditCapacity = 10_000, bool keysRead = true)
    {
        Sys = sys ?? new FakeSys();
        configure?.Invoke(Options);
        _loggerFactory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(Logs));
        Registry.Servers[Server] = new Server(Server, new TypeRef(TypeId.FromTrusted("generic.server"), new SemVersion(1, 0, 0)), Connection, null,
            "srv-1", null, "Server", Location, [], new Dictionary<string, WpValue>(), true, false, 1);
        Connections.Known.Add(Connection);
        Types.Types[DoorType.Ref] = DoorType;
        AddDoor(Door);
        Authorizer.Allowed[Operator] = CommandConstraints.None;
        Authorizer.Allowed[Supervisor] = new CommandConstraints(MayRaiseToCritical: true);
        Authorizer.Approvers.Add(Supervisor);

        Metrics = new CommandMetrics(Meters);
        AuditTrail = new CommandAudit(Time, _loggerFactory.CreateLogger<CommandAudit>(), Audit, Names, auditCapacity);
        Codec = new CommandRecordCodec(_shared.Value.Records);
        Directory = new CommandDirectory(Options);
        if (keysRead)
        {
            Directory.Keys.End(Directory.Keys.Begin().Stream, 0); // nothing in the log
        }

        var waiters = new CommandWaiters();
        Processor = new CommandProcessor(Directory, Codec, waiters, Metrics, _loggerFactory.CreateLogger<CommandProcessor>(), State, AuditTrail);
        Partitions = new FakePartitions(Processor, Time);
        Operations = new FakeOperations([new CommandOperationHandler(Processor, Directory, Codec), new DispatchOperationHandler(Processor, Codec, ownership)], Partitions);
        StepUpGuard = new StepUpGuard(StepUp);
        var rights = authorizer ?? Authorizer;
        Validator = new CommandValidator(Registry, Types, _shared.Value.Values, rights, StepUpGuard, Connections, Options);
        Groups = new GroupCommandCoordinator(Sys, _shared.Value.Records, Options, Time, _loggerFactory.CreateLogger<GroupCommandCoordinator>());
        Groups.Write(true); // alone, and nothing in the log
        var waiting = new CommandRights(rights, Registry, Types);
        Service = new CommandService(Validator, Processor, Directory, Operations, waiters, Registry, Types, _shared.Value.Values, rights, StepUpGuard, Time, Metrics,
            Groups, new GroupClientKeys(Sys, _shared.Value.Records, Options, Time), waiting, AuditTrail);
        if (dispatch)
        {
            var services = new DispatchServices(Processor, Partitions, Operations, waiters, Codec, Channel, Connections, Registry, Types, Options, Time,
                _loggerFactory.CreateLogger<CommandDispatch>(), waiting, rights, AuditTrail, ownership, Names);
            Dispatch = new CommandDispatch(services, Types, Metrics);
        }
    }

    /// <summary>What the service asks of the partitions.</summary>
    public FakeOperations Operations { get; }

    /// <summary>What was written to the audit.</summary>
    public RecordingAudit Audit { get; } = new();

    public CommandAudit AuditTrail { get; }

    public FakeNames Names { get; } = new();

    /// <summary>The current property values the verification reads (the state module's, CMD §9).</summary>
    public FakeState State { get; } = new();

    /// <summary>The group records appended to <c>WP_SYS</c>.</summary>
    public FakeSys Sys { get; }

    public GroupCommandCoordinator Groups { get; }

    /// <summary>
    /// Appends a <c>property</c> record of <paramref name="device"/> (as the ingest would) and updates <see cref="State"/>
    /// first, as STA (order 100) does before the commands subscriber.
    /// </summary>
    public Task PropertyAsync(DeviceId device, PropertyPath path, WpValue value)
    {
        State.Set(device, path, value);
        var now = Time.GetUtcNow();
        var body = _shared.Value.Records.SerializeBody(RecordKinds.Property, new PropertyRecordBody(path.Value, value, Quality.Good, null));
        var envelope = new LogEnvelope(Guid.CreateVersion7(now), RecordKinds.Property, now, now, Partitioning.Of(device), device, null,
            RecordOrigin.System, RecordCorrelation.None, body);
        return Partitions.DeliverAsync(Partitioning.Of(device), envelope);
    }

    /// <summary>The connector channel seen by the dispatch (calls wait until the test completes them, unless a handler is set).</summary>
    public FakeChannel Channel { get; } = new();

    /// <summary>The dispatch, when the harness was built with <c>dispatch: true</c>.</summary>
    public CommandDispatch? Dispatch { get; }

    public FakeTimeProvider Time { get; } = TestTime.CreateProvider();

    public LogCollector Logs { get; } = new();

    public ILogger<T> LoggerOf<T>() => _loggerFactory.CreateLogger<T>();

    public TestMeterFactory Meters { get; } = new();

    public CommandsOptions Options { get; } = new();

    public FakeRegistry Registry { get; } = new();

    public FakeTypes Types { get; } = new();

    public TestAuthorizer Authorizer { get; } = new();

    public FakeStepUp StepUp { get; } = new();

    public FakeConnections Connections { get; } = new();

    public CommandMetrics Metrics { get; }

    public CommandRecordCodec Codec { get; }

    public CommandDirectory Directory { get; }

    public CommandProcessor Processor { get; }

    public FakePartitions Partitions { get; }

    public StepUpGuard StepUpGuard { get; }

    public CommandValidator Validator { get; }

    public CommandService Service { get; }

    public static ILogRecordTypeRegistry Records => _shared.Value.Records;

    public static IValueValidator Values => _shared.Value.Values;

    public ConnectionId Connection { get; } = TestIds.Of<ConnectionId>(1);

    public ServerId Server { get; } = TestIds.Server(1);

    public LocationId Location { get; } = TestIds.Of<LocationId>(1);

    public DeviceId Door { get; } = TestIds.Device(1);

    /// <summary>An operator allowed every command under no constraint.</summary>
    public UserId Operator { get; } = TestIds.User(1);

    /// <summary>A supervisor allowed everything, holding <c>commands.priority.critical</c>, and an approver.</summary>
    public UserId Supervisor { get; } = TestIds.User(2);

    public SessionId Session { get; } = TestIds.Of<SessionId>(1);

    /// <summary>
    /// A door: <c>openable.open</c> (normal, expected effect position = open within 5 s), <c>openable.unlockFor</c>
    /// (duration 1…3600 s default 5, level 0…100 decimal, mode normal|emergency — emergency is critical),
    /// <c>maintenance.reset</c> (sensitive), <c>lockdown.engage</c> (critical), <c>tamper.test</c> (optional capability).
    /// </summary>
    public static DeviceTypeDefinition DoorType { get; } = BuildDoorType();

    public CommandIssuer.User User(UserId? user = null, ClientKind client = ClientKind.Desktop) =>
        new(user ?? Operator, Session, client, "ws-1");

    public DeviceId AddDoor(DeviceId id, bool enabled = true, bool orphaned = false, params string[] unsupported)
    {
        Registry.Devices[id] = new Device(id, DoorType.Ref, Server, null, "door-" + id.Value, null, "Door", Location, [],
            new Dictionary<string, WpValue>(), new Dictionary<CustomFieldId, WpValue>(),
            new HashSet<CapabilityId>(unsupported.Select(CapabilityId.FromTrusted)), null, enabled, false, orphaned, TestTime.Start, 1);
        return id;
    }

    public static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    public CommandRequest Request(CommandPath? path = null, string arguments = "{}", CommandIssuer? issuer = null, string? reason = null,
        string? stepUp = null, string? key = null, CommandPriority? priority = null, DateTimeOffset? notBefore = null,
        TimeSpan? timeout = null, RecordCorrelation? correlation = null, DeviceId? target = null) =>
        new(new CommandTargetSpec.Device(target ?? Door), path ?? Open, Json(arguments), issuer ?? User(), reason, stepUp, key, priority,
            notBefore, timeout, correlation);

    public async Task<CommandAccepted> AcceptAsync(CommandRequest request) =>
        (await Service.RequestAsync(request, TestContext.Current.CancellationToken)).ShouldBeSuccess();

    /// <summary>Records of the in-memory log, in append order.</summary>
    public IReadOnlyList<LogRecord> Log => Partitions.Log;

    public IReadOnlyList<LogRecord> RecordsOf(CommandId id) => [.. Log.Where(r => r.Envelope.Corr.Command == id)];

    public Command Command(CommandId id) => Service.Get(id).ShouldBeSuccess();

    /// <summary>A lifecycle record of a later task (dispatch, outcome, verification) for <paramref name="id"/>, applied in its partition.</summary>
    public Task DeliverAsync<TBody>(CommandId id, string kind, TBody body)
    {
        var command = Command(id);
        return Partitions.DeliverAsync(Partitioning.Of(command.Target), Codec.Envelope(kind, command, body, Time.GetUtcNow()));
    }

    /// <summary>The records another node wrote for one of its partitions, as the follower of this node hands them on (PIP §7.5).</summary>
    public void Follow(IEnumerable<LogRecord> records)
    {
        foreach (var partition in records.GroupBy(r => r.Envelope.P))
        {
            Processor.OnRecords(partition.Key, [.. partition], recovering: true, followed: true);
        }
    }

    /// <summary>Reads the group records nobody gave this node yet, as <see cref="GroupFollower"/> does; tells how many.</summary>
    public int ReadGroups()
    {
        var all = Sys.Records;
        var before = _groupsRead;
        for (; _groupsRead < all.Count; _groupsRead++)
        {
            Groups.Apply(new LogRecord(_groupsRead + 1, all[_groupsRead]));
        }

        return all.Count - before;
    }

    public Task TickAsync(DeviceId? device = null) => Partitions.TickAsync(Partitioning.Of(device ?? Door));

    /// <summary>Stops the dispatch (if any), then disposes the rest.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Dispatch is { } dispatch)
        {
            Channel.ReleaseAll();
            await dispatch.DisposeAsync();
        }

        await Groups.DisposeAsync();
        Audit.Refuse = false;
        await AuditTrail.DisposeAsync();

        Dispose();
    }

    public void Dispose()
    {
        Metrics.Dispose();
        Meters.Dispose();
        _loggerFactory.Dispose();
    }

    private static (IValueValidator, ILogRecordTypeRegistry) Load()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWatchpointModel();
        services.AddWatchpointPipeline(new ConfigurationBuilder().Build());
        var provider = services.BuildServiceProvider();
        return (provider.GetRequiredService<IValueValidator>(), provider.GetRequiredService<ILogRecordTypeRegistry>());
    }

    private static DeviceTypeDefinition BuildDoorType()
    {
        static ParameterSchema Schema(string json) => new(Json(json));
        var none = Schema("""{"type":"object","properties":{}}""");
        var unlock = Schema("""
            {"type":"object","properties":{
              "duration":{"type":"integer","minimum":1,"maximum":3600,"default":5},
              "level":{"type":"number","minimum":0,"maximum":100},
              "mode":{"type":"string","enum":["normal","emergency"],"default":"normal"}}}
            """);
        var noRisk = new Dictionary<string, IReadOnlyDictionary<string, Risk>>();
        var byMode = new Dictionary<string, IReadOnlyDictionary<string, Risk>> { ["mode"] = new Dictionary<string, Risk> { ["emergency"] = Risk.Critical } };
        CommandDefinition Def(CommandPath path, ParameterSchema schema, Risk risk, IReadOnlyDictionary<string, IReadOnlyDictionary<string, Risk>> riskBy,
            ExpectedEffect? effect = null) => new(path, schema, risk, riskBy, TimeSpan.FromSeconds(10), Idempotent: true, Batchable: true, effect);
        var commands = new[]
        {
            Def(Open, none, Risk.Normal, noRisk, new ExpectedEffect(Position, WpValue.Enum("open"), null, TimeSpan.FromSeconds(5))),
            Def(UnlockFor, unlock, Risk.Normal, byMode),
            Def(Reset, none, Risk.Sensitive, noRisk),
            Def(Lockdown, none, Risk.Critical, noRisk),
            Def(TamperTest, none, Risk.Normal, noRisk),
        }.ToDictionary(d => d.Path);
        var reference = new TypeRef(TypeId.FromTrusted("ac.door"), new SemVersion(1, 0, 0));
        return new DeviceTypeDefinition
        {
            Ref = reference,
            Role = TypeRole.Device,
            Category = Category.Generic,
            Source = "standard",
            Lineage = [reference],
            Capabilities = commands.Keys.Select(p => p.Capability).Distinct()
                .ToDictionary(c => c, c => new CapabilityUseDefinition(c, new SemVersion(1, 0, 0), c.Value == "tamper")),
            Properties = new Dictionary<PropertyPath, PropertyDefinition>(),
            Commands = commands,
            Events = new Dictionary<EventPath, EventDefinition>(),
            Attributes = none,
            AllowedChildTypes = [],
            LicenceClass = LicenceClass.Full,
            Display = new TypeDisplay("door", "ac.door", "health.connectivity"),
            StateOverrides = [],
            DefaultAlarmRules = [],
            DefaultLinks = [],
        };
    }
}

/// <summary>
/// The rights hook as the tests see it: <b>deny by default</b> — an identity not in <see cref="Allowed"/> is refused
/// with <c>common.forbidden</c>. <see cref="Denial"/> overrides every decision (outside schedule…).
/// </summary>
internal sealed class TestAuthorizer : ICommandAuthorizer
{
    public Dictionary<UserId, CommandConstraints> Allowed { get; } = [];

    public HashSet<UserId> Approvers { get; } = [];

    public Dictionary<UserId, int> PtzPriorities { get; } = [];

    public int PtzPriorityOf(UserId user, DeviceId camera, DateTimeOffset now) => PtzPriorities.GetValueOrDefault(user, 5);

    public Error? Denial { get; set; }

    /// <summary>Has the last word for a device.</summary>
    public Func<Device, CommandAuthorization, CommandAuthorization>? Decide { get; set; }

    public bool MayMissChanges { get; set; }

    public int Calls { get; private set; }

    /// <summary>The time of the last decision.</summary>
    public DateTimeOffset DecidedFor { get; private set; }

    public CommandAuthorization Authorize(CommandIssuer issuer, Device device, CommandDefinition command, Risk effectiveRisk,
        IReadOnlyDictionary<string, WpValue> arguments, DateTimeOffset now)
    {
        Calls++;
        DecidedFor = now;
        if (Denial is { } denial)
        {
            return CommandAuthorization.Deny(denial);
        }

        var decision = Allowed.TryGetValue(issuer.Identity, out var constraints)
            ? CommandAuthorization.Allow(constraints)
            : CommandAuthorization.Deny(CommonErrors.Forbidden(FallbackCommandAuthorizer.Permission(command)));
        return Decide?.Invoke(device, decision) ?? decision;
    }

    public bool CanApprove(UserId approver, Command command, DateTimeOffset now) => Approvers.Contains(approver);

    /// <summary>The devices the issuers may see (<see langword="null"/>: all).</summary>
    public IReadOnlySet<DeviceId>? Visible { get; set; }

    public IReadOnlySet<DeviceId>? VisibleDevices(CommandIssuer issuer) => Visible;
}

internal sealed class RecordingAudit : IAuditSink
{
    public ConcurrentQueue<AuditRecord> Records { get; } = [];

    /// <summary>The audit takes nothing.</summary>
    public volatile bool Refuse;

    public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
    {
        if (Refuse)
        {
            throw new InvalidOperationException("no audit");
        }

        Records.Enqueue(record);
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeNames : IUserNames
{
    public string? NameOf(UserId? id) => id == TestIds.User(1) ? "Olga Operator" : id == TestIds.User(2) ? "Sam Supervisor" : null;
}

internal sealed class FakeStepUp : IStepUpValidator
{
    public HashSet<(string Token, SessionId Session)> Valid { get; } = [];

    public Result Validate(string stepUpToken, SessionId session) =>
        Valid.Contains((stepUpToken, session)) ? Result.Success() : IdentityErrors.StepUpRequired();
}

internal sealed class FakeState : ICommandStateView
{
    private readonly Dictionary<(DeviceId, PropertyPath), WpValue> _values = [];

    public void Set(DeviceId device, PropertyPath path, WpValue value)
    {
        lock (_values)
        {
            _values[(device, path)] = value;
        }
    }

    /// <summary>What a record keeps of every value.</summary>
    public WpValue? Kept { get; set; }

    public WpValue ToRecord(DeviceId device, PropertyPath property, WpValue value) => Kept ?? value;

    public WpValue? Current(DeviceId device, PropertyPath property)
    {
        lock (_values)
        {
            return _values.TryGetValue((device, property), out var value) ? value : null;
        }
    }
}

/// <summary>The records the group coordinator appends to <c>WP_SYS</c>, in order.</summary>
internal sealed class FakeSys : ICommandSysRecords
{
    private readonly List<LogEnvelope> _records = [];

    public IReadOnlyList<LogEnvelope> Records
    {
        get
        {
            lock (_records)
            {
                return [.. _records];
            }
        }
    }

    public ValueTask AppendAsync(LogEnvelope record, CancellationToken ct)
    {
        var valid = record.Validate(LogStream.Sys);
        if (!valid.IsSuccess)
        {
            throw new InvalidOperationException($"Invalid WP_SYS record {record.Kind}: {valid.Error.Code.Value}");
        }

        lock (_records)
        {
            Appending?.Invoke(record);
            _records.Add(record);
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>Runs just before a record is stored (another node that is faster).</summary>
    public Action<LogEnvelope>? Appending { get; set; }

    /// <summary>The log does not answer.</summary>
    public bool Unavailable { get; set; }

    /// <summary>Puts another record in the place of one.</summary>
    public void Replace(Guid id, LogEnvelope record)
    {
        lock (_records)
        {
            _records[_records.FindIndex(r => r.Id == id)] = record;
        }
    }

    public void Store(LogEnvelope record)
    {
        lock (_records)
        {
            _records.Add(record);
        }
    }

    public async IAsyncEnumerable<LogFollowerBatch> ReadRequestedAsync(long fromSequence, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Yield();
        if (Unavailable)
        {
            throw new PipelineException(PipelineErrors.LogUnavailable("test"));
        }

        var all = Records;
        yield return new LogFollowerBatch(
            [.. all.Select((r, i) => new LogRecord(i + 1, r)).Skip(Math.Max(0, (int)fromSequence - 1)).Where(r => r.Envelope.Kind == CommandGroupRecordKinds.Requested)], all.Count);
    }
}

internal sealed class FakeConnections : ICommandConnections
{
    public HashSet<ConnectionId> UpgradingNow { get; } = [];

    public bool Upgrading(ConnectionId connection) => UpgradingNow.Contains(connection);

    private readonly Dictionary<ConnectionId, ConnectionState> _states = [];

    public event EventHandler<ConnectionId>? StateChanged;

    public HashSet<ConnectionId> Known { get; } = [];

    public bool Exists(ConnectionId connection) => Known.Contains(connection);

    public ConnectionState State(ConnectionId connection)
    {
        lock (_states)
        {
            return _states.GetValueOrDefault(connection, Known.Contains(connection) ? ConnectionState.Connected : ConnectionState.Disabled);
        }
    }

    public string? PackageOf(ConnectionId connection) => Known.Contains(connection) ? "sim" : null;

    /// <summary>Changes the state of a connection and raises <see cref="StateChanged"/>.</summary>
    public void Set(ConnectionId connection, ConnectionState state)
    {
        lock (_states)
        {
            _states[connection] = state;
        }

        StateChanged?.Invoke(this, connection);
    }
}

internal sealed class FakeTypes : ITypeCatalog
{
    public Dictionary<TypeRef, DeviceTypeDefinition> Types { get; } = [];

    public long Revision => 1;

    public event EventHandler<CatalogChangedEventArgs>? Changed { add { } remove { } }

    public Result<DeviceTypeDefinition> Get(TypeRef type) =>
        Types.TryGetValue(type, out var definition) ? definition : Error.NotFound("model.type.not_found", ("typeId", type.Id.Value));

    public Result<DeviceTypeDefinition> GetLatest(TypeId id, int major) => throw new NotSupportedException();

    public IReadOnlyList<DeviceTypeDefinition> List(TypeQuery query) => [.. Types.Values];

    public Result<CapabilityDefinition> GetCapability(CapabilityId id, SemVersion version) => throw new NotSupportedException();

    public Task<Result<CatalogChange>> RegisterPackageAsync(PackageId package, SemVersion packageVersion, PackageTypeDocuments documents, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<Result> UnregisterPackageAsync(PackageId package, SemVersion packageVersion, CancellationToken ct) => throw new NotSupportedException();
}

internal sealed class FakeRegistry : IRegistryReader
{
    /// <summary>A test adds devices while the dispatcher reads: a plain dictionary that grows hides the ones it has for a moment.</summary>
    public ConcurrentDictionary<DeviceId, Device> Devices { get; } = [];

    public Dictionary<ServerId, Server> Servers { get; } = [];

    public long Revision => 1;

    public Site Site => throw new NotSupportedException();

    public event EventHandler<RegistryChangedEventArgs>? Changed { add { } remove { } }

    public Result<Device> GetDevice(DeviceId id) =>
        Devices.TryGetValue(id, out var device) ? device : Error.NotFound("registry.device.not_found", ("id", id.Value));

    public Result<Server> GetServer(ServerId id) =>
        Servers.TryGetValue(id, out var server) ? server : Error.NotFound("registry.server.not_found", ("id", id.Value));

    public Page<Device> QueryDevices(DeviceQuery query, PageRequest page) =>
        new([.. Devices.Values.Where(d => query.Within is null || query.Within.Contains(d.Id)).OrderBy(d => d.Id.Value)], null);

    public Result<Location> GetLocation(LocationId id) => throw new NotSupportedException();

    public IReadOnlyList<Location> GetLocationTree() => throw new NotSupportedException();

    public IReadOnlyList<Location> GetAncestors(LocationId id) => throw new NotSupportedException();

    public Result<Device> FindDeviceByNativeId(ServerId server, string nativeId) => throw new NotSupportedException();

    public IReadOnlyList<Server> GetServersOfConnection(ConnectionId connection) => throw new NotSupportedException();

    public IReadOnlyList<Device> GetChildren(DeviceId parent) => throw new NotSupportedException();

    public IReadOnlyList<DeviceLink> GetLinks(DeviceId device, LinkKind? kind = null, LinkDirection direction = LinkDirection.Both) => throw new NotSupportedException();

    public Result<DeviceLink> GetLink(LinkId id) => throw new NotSupportedException();

    public Page<Server> QueryServers(ServerQuery query, PageRequest page) => throw new NotSupportedException();

    public IReadOnlyList<Tag> GetTags() => throw new NotSupportedException();

    public IReadOnlyList<TagFamily> GetTagFamilies() => throw new NotSupportedException();

    public IReadOnlyList<CustomFieldDefinition> GetCustomFields(CustomFieldTarget target) => throw new NotSupportedException();

    public DeviceEnrichment GetEnrichment(DeviceId id) => throw new NotSupportedException();
}

/// <summary>
/// Runs command work like the pipeline's posted work (PIP §7.3): one call at a time per partition; the records the work
/// (or a tick) emits are validated as log envelopes, appended in one batch with consecutive sequences and given to the
/// processor before the next work of the partition runs.
/// </summary>
internal sealed class FakePartitions(CommandProcessor processor, TimeProvider time) : ICommandPartitions
{
    private readonly SemaphoreSlim[] _partitions = [.. Enumerable.Range(0, Partitioning.PartitionCount).Select(_ => new SemaphoreSlim(1, 1))];
    private readonly List<LogRecord> _log = [];
    private long _sequence;
    private int _running;

    public IReadOnlyList<LogRecord> Log
    {
        get
        {
            lock (_log)
            {
                return [.. _log];
            }
        }
    }

    /// <summary>What was appended, for the other nodes.</summary>
    public event Action<IReadOnlyList<LogRecord>>? Appended;

    /// <summary>The most works that ever ran at the same time in one partition (must stay 1).</summary>
    public int MaxConcurrent { get; private set; }

    /// <summary>Awaited between the work and the append: widens the window in which a racing update could interleave.</summary>
    public Func<Task>? BetweenWorkAndAppend { get; set; }

    /// <summary>The kinds of records the log refuses for good: the worker goes on without them.</summary>
    public Func<string, bool>? LogRefuses { get; set; }

    /// <summary>How many records it refused.</summary>
    public int Refused { get; private set; }

    /// <summary>Whether this node owns a partition (cluster); <see langword="null"/>: every partition (one node).</summary>
    public Func<int, bool>? Owns { get; set; }

    public async Task<T> RunAsync<T>(int partition, Func<ICommandEmitter, T> work, CancellationToken ct)
    {
        if (Owns is { } owns && !owns(partition))
        {
            throw new PipelineException(PipelineErrors.PartitionNotOwned(partition));
        }

        await _partitions[partition].WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var running = Interlocked.Increment(ref _running);
            MaxConcurrent = Math.Max(MaxConcurrent, running);
            var emitter = new Emitter(partition, time.GetUtcNow());
            var result = work(emitter);
            if (BetweenWorkAndAppend is { } pause)
            {
                await pause().ConfigureAwait(false);
            }

            Append(partition, emitter.Records);
            return result;
        }
        finally
        {
            Interlocked.Decrement(ref _running);
            _partitions[partition].Release();
        }
    }

    public async Task TickAsync(int partition)
    {
        await _partitions[partition].WaitAsync().ConfigureAwait(false);
        try
        {
            var emitter = new Emitter(partition, time.GetUtcNow());
            processor.OnTick(emitter);
            Append(partition, emitter.Records);
        }
        finally
        {
            _partitions[partition].Release();
        }
    }

    public async Task DeliverAsync(int partition, LogEnvelope record)
    {
        await _partitions[partition].WaitAsync().ConfigureAwait(false);
        try
        {
            Append(partition, [record]);
        }
        finally
        {
            _partitions[partition].Release();
        }
    }

    private void Append(int partition, List<LogEnvelope> envelopes)
    {
        if (LogRefuses is { } refuses)
        {
            Refused += envelopes.RemoveAll(e => refuses(e.Kind));
        }

        if (envelopes.Count == 0)
        {
            return;
        }

        var records = new List<LogRecord>(envelopes.Count);
        lock (_log)
        {
            foreach (var envelope in envelopes)
            {
                var valid = envelope.Validate(LogStream.Log);
                if (!valid.IsSuccess || envelope.P != partition)
                {
                    throw new InvalidOperationException($"Invalid record {envelope.Kind}: {(valid.IsSuccess ? "partition" : valid.Error.Code.Value)}");
                }

                var record = new LogRecord(++_sequence, envelope) { SchemaVersion = 1 };
                _log.Add(record);
                records.Add(record);
            }
        }

        // Follow-up records (verification, CMD §9) are appended after the batch, as PIP §7.3 does.
        var followUps = new Emitter(partition, time.GetUtcNow());
        processor.OnRecords(partition, records, recovering: false, followUps);
        Appended?.Invoke(records);
        Append(partition, followUps.Records);
    }

    private sealed class Emitter(int partition, DateTimeOffset now) : ICommandEmitter
    {
        public List<LogEnvelope> Records { get; } = [];

        public int Partition => partition;

        public DateTimeOffset Now => now;

        public void Emit(LogEnvelope record) => Records.Add(record);
    }
}

/// <summary>Meters of one harness (tests run in parallel).</summary>
internal sealed class TestMeterFactory : IMeterFactory
{
    private readonly List<Meter> _meters = [];
    private readonly List<(string Instrument, KeyValuePair<string, object?>[] Tags, double Value)> _measurements = [];
    private readonly MeterListener _listener = new();

    public TestMeterFactory()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            lock (_meters)
            {
                if (_meters.Contains(instrument.Meter))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, tags, value));
        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument, tags, value));
        _listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Add(instrument, tags, value));
        _listener.Start();
    }

    /// <summary>Records the current values of the observable instruments (gauges).</summary>
    public void Observe() => _listener.RecordObservableInstruments();

    /// <summary>The measurements of an instrument carrying every given tag, oldest first.</summary>
    public List<double> Values(string instrument, params (string Tag, string Value)[] tags)
    {
        lock (_measurements)
        {
            return [.. _measurements
                .Where(m => m.Instrument == instrument && tags.All(w => m.Tags.Any(t => t.Key == w.Tag && Equals(t.Value?.ToString(), w.Value))))
                .Select(m => m.Value)];
        }
    }

    public Meter Create(MeterOptions options)
    {
        var meter = new Meter(options);
        lock (_meters)
        {
            _meters.Add(meter);
        }

        return meter;
    }

    public double Sum(string instrument, string tag, string value)
    {
        lock (_measurements)
        {
            return _measurements
                .Where(m => m.Instrument == instrument && m.Tags.Any(t => t.Key == tag && Equals(t.Value, value)))
                .Sum(m => m.Value);
        }
    }

    public int Count(string instrument)
    {
        lock (_measurements)
        {
            return _measurements.Count(m => m.Instrument == instrument);
        }
    }

    public void Dispose()
    {
        _listener.Dispose();
        foreach (var meter in _meters)
        {
            meter.Dispose();
        }
    }

    private void Add(Instrument instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags, double value)
    {
        lock (_measurements)
        {
            _measurements.Add((instrument.Name, tags.ToArray(), value));
        }
    }
}

/// <summary>The operations on partitions (PIP §8.3): run on this harness, or on the one that runs the partition.</summary>
internal sealed class FakeOperations(IReadOnlyList<IPartitionOperationHandler> handlers, FakePartitions partitions) : IPartitionOperations
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _asked = new();
    private int _steps;

    /// <summary>The harness that runs a partition; <see langword="null"/>: this one.</summary>
    public Func<int, CommandsHarness?>? Owner { get; set; }

    /// <summary>The partitions nobody runs.</summary>
    public Func<int, bool> Unowned { get; set; } = _ => false;

    /// <summary>The partitions whose owner does it and is gone before it answers.</summary>
    public Func<int, bool> LosesAnswer { get; set; } = _ => false;

    /// <summary>Awaited before the owner of a partition gets an operation.</summary>
    public Func<int, Task>? OnTheWay { get; set; }

    /// <summary>How many steps of the dispatch were answered by the owner.</summary>
    public int Steps => Volatile.Read(ref _steps);

    /// <summary>The operations asked for, with the size of the request.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<(int Partition, Guid Id, int Bytes)> Asked { get; } = [];

    public async Task<PartitionOperationResult> InvokeAsync(int partition, string name, Guid id, ReadOnlyMemory<byte> request, CancellationToken ct)
    {
        if (name == CommandOperationHandler.OperationName)
        {
            Asked.Enqueue((partition, id, request.Length));
        }

        if (OnTheWay is { } way)
        {
            await way(partition).WaitAsync(ct);
        }

        if (Unowned(partition) || (Owner?.Invoke(partition) is null && partitions.Owns?.Invoke(partition) == false))
        {
            throw new PipelineException(PipelineErrors.OperationNotTaken());
        }

        var other = Owner?.Invoke(partition);
        var (body, kept) = await (other?.Operations ?? this).RunAsync(partition, name, id, request, ct);
        if (name == DispatchOperationHandler.OperationName)
        {
            Interlocked.Increment(ref _steps);
        }

        return LosesAnswer(partition) || !kept
            ? throw new PipelineException(PipelineErrors.OperationNotConfirmed())
            : new PartitionOperationResult(body, other is null);
    }

    private async Task<(ReadOnlyMemory<byte> Body, bool Kept)> RunAsync(int partition, string name, Guid id, ReadOnlyMemory<byte> request, CancellationToken ct)
    {
        // An operation that comes a second time finds in the log what the first one did.
        var recorded = _asked.TryAdd(id, 0) ? null : partitions.Log.Select(r => r.Envelope.Id).ToHashSet();
        var refused = partitions.Refused;
        var answer = await partitions.RunAsync(partition, emitter =>
        {
            var operation = new PartitionOperation(id, request, recorded);
            return handlers.Single(h => h.Name == name) is DispatchOperationHandler dispatch
                ? dispatch.Run(emitter, operation)
                : handlers.OfType<CommandOperationHandler>().Single().Run(emitter, operation);
        }, ct) ?? throw new PipelineException(PipelineErrors.OperationNotYet());
        var kept = partitions.Refused == refused;
        if (!kept)
        {
            answer.Refused?.Invoke();
        }

        return (answer.Body, kept);
    }
}
