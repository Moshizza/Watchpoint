using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Shouldly;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal;
using Watchpoint.Events;
using Watchpoint.Events.Internal;
using Watchpoint.IntegrationTests.Pipeline;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry;
using Watchpoint.Registry.Contracts;
using Watchpoint.State;
using Watchpoint.State.Contracts;
using Watchpoint.State.Internal;
using Watchpoint.Storage.Contracts;
using Watchpoint.Storage.Postgres;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.State;

/// <summary>
/// Snapshots and recovery of the state module (spec STA §8, §13) on PostgreSQL and NATS, composed like in the host:
/// Storage, Model, Registry, Pipeline and State. A "life" of the node is one service provider; the database and the
/// NATS scope outlive it.
/// </summary>
[Trait("layer", "I")]
[Trait("spec", "STA")]
public sealed class StateIntegrationTests(PostgresContainerFixture postgres, NatsContainerFixture nats) : IAsyncDisposable
{
    private static readonly ChangeContext _context = new(UserId.New(), "api", null, "integration-test");
    private readonly List<IAsyncDisposable> _owned = [];
    private long _logBytes = 64L * 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (var owned in Enumerable.Reverse(_owned))
        {
            await owned.DisposeAsync();
        }
    }

    [Fact]
    public async Task STA_I_001_Snapshot_persisted_to_postgresql()
    {
        var (db, scope) = await PrepareAsync(nameof(STA_I_001_Snapshot_persisted_to_postgresql));
        await using var node = await StartLifeAsync(db, scope, seed: (n, c) => SeedAsync(n, c, servers: 1, doorsPerServer: 20), snapshotInterval: "PT1S");
        await IngestAsync(node, "open");

        // The devices changed; the server, restored from the registry and unchanged since, needs no item yet.
        var entities = 20;
        var partitions = node.Devices.Select(d => Partitioning.Of(d.Id)).Distinct().Count();
        var deadline = Stopwatch.GetTimestamp() + (long)(TestTimeouts.Container.TotalSeconds * Stopwatch.Frequency);
        while (await CountAsync(db, "SELECT count(*) FROM wp_state.items WHERE kind = 'device'") < entities
            || await CountAsync(db, "SELECT count(*) FROM wp_state.checkpoints WHERE consumer = 'state' AND sequence > 0") < partitions)
        {
            Stopwatch.GetTimestamp().ShouldBeLessThan(deadline, "the snapshot was not written");
            await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, Ct);
        }

        (await CountAsync(db, "SELECT count(*) FROM wp_state.items WHERE kind = 'device' AND payload ? 'properties' AND NOT payload ? 'summary'")).ShouldBe(entities);
    }

    [Fact]
    public async Task STA_I_002_Restart_restores_state()
    {
        var (db, scope) = await PrepareAsync(nameof(STA_I_002_Restart_restores_state));
        List<string> before;
        Node first;
        await using (first = await StartLifeAsync(db, scope, seed: (n, c) => SeedAsync(n, c, servers: 1, doorsPerServer: 30)))
        {
            await IngestAsync(first, "closed");
            await IngestAsync(first, "open", take: 10);
            await WaitAppliedAsync(first);
            before = Normalised(first);
            await first.StopGracefullyAsync();
        }

        await using var second = await StartLifeAsync(db, scope, devices: first.Devices, servers: first.Servers);

        Normalised(second).ShouldBe(before);
        second.Lifecycle.Recovered.ShouldBeTrue();
        second.Logs.WithEventId(1701).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task STA_I_003_Crash_restores_state()
    {
        var (db, scope) = await PrepareAsync(nameof(STA_I_003_Crash_restores_state));
        List<string> before;
        Node first;
        await using (first = await StartLifeAsync(db, scope, seed: (n, c) => SeedAsync(n, c, servers: 1, doorsPerServer: 30)))
        {
            await IngestAsync(first, "closed");
            await WaitAppliedAsync(first);
            (await first.Services.GetRequiredService<Snapshotter>().SnapshotAsync(onWorkers: true, Ct)).ShouldBeTrue();

            // Acknowledged after the snapshot: only the log holds them. The node then dies without a shutdown snapshot.
            await IngestAsync(first, "forced", take: 15);
            await WaitAppliedAsync(first);
            before = Normalised(first);
        }

        await using var second = await StartLifeAsync(db, scope, devices: first.Devices, servers: first.Servers);

        Normalised(second).ShouldBe(before);
        foreach (var (device, index) in first.Devices.Select((d, i) => (d, i)))
        {
            second.Reader.Get(device.Id.Value).Value.Properties[IngestNode.Position].Value.ShouldBe(WpValue.Enum(index < 15 ? "forced" : "closed"));
        }
    }

    [Fact]
    public async Task STA_I_011_Personal_data_past_the_limit_or_erased_leaves_the_state_the_snapshot_and_a_restarted_node()
    {
        var (db, scope) = await PrepareAsync(nameof(STA_I_011_Personal_data_past_the_limit_or_erased_leaves_the_state_the_snapshot_and_a_restarted_node));
        var limit = new SiteLimit();
        void Configure(IServiceCollection services) => services.AddSingleton<IPersonalDataLimit>(limit);
        var at = TimeProvider.System.GetUtcNow();
        var old = at - TimeSpan.FromDays(40);
        Node first;
        await using (first = await StartLifeAsync(db, scope, seed: (n, c) => SeedAsync(n, c, servers: 1, doorsPerServer: 3, "ac.reader"), configure: Configure))
        {
            await AccessAsync(first, 0, "h-old", old);
            await AccessAsync(first, 1, "h-1", at);
            await AccessAsync(first, 2, "h-2", at);
            await WaitAppliedAsync(first);
            (await first.Services.GetRequiredService<Snapshotter>().SnapshotAsync(onWorkers: true, Ct)).ShouldBeTrue();
            (await CountAsync(db, Named)).ShouldBe(3);

            limit.Limit = TimeSpan.FromDays(30);
            await Eventually.UntilAsync(() => !Shows(first, 0, "h-old"), TestTimeouts.Container, "the next tick clears what is past the limit", ct: Ct);
            (await first.Services.GetRequiredService<IStatePrivacy>().EraseSubjectAsync("h-1", Ct)).ShouldBe(1);
            await WaitAppliedAsync(first);
            await first.StopGracefullyAsync();
        }

        (await CountAsync(db, Named)).ShouldBe(1, "the stored state has only who is left");
        await using var second = await StartLifeAsync(db, scope, devices: first.Devices, servers: first.Servers, configure: Configure);
        Shows(second, 0, "Ann").ShouldBeFalse();
        Shows(second, 1, "Ann").ShouldBeFalse();
        Shows(second, 1, "granted").ShouldBeTrue();
        Shows(second, 2, "h-2").ShouldBeTrue();

        (await AccessAsync(second, 1, "h-1", at)).Unchanged.ShouldBe(1);
        (await AccessAsync(second, 0, "h-old", old)).Unchanged.ShouldBe(1);
    }

    private const string Named = "SELECT count(*) FROM wp_state.items WHERE payload::text LIKE '%Ann Example%'";

    private static readonly PropertyPath _lastAccess = PropertyPath.FromTrusted("accessEvents.lastAccess");

    private static bool Shows(Node node, int device, string text) =>
        node.Reader.Get(node.Devices[device].Id.Value).Value.Properties[_lastAccess].Value?.ToString().Contains(text, StringComparison.Ordinal) == true;

    private static async Task<IngestResult> AccessAsync(Node node, int device, string person, DateTimeOffset source)
    {
        var value = WpValue.Object(System.Text.Json.JsonSerializer.SerializeToElement(
            new { result = "granted", holderName = "Ann Example", holderRef = person }));
        var result = await node.Services.GetRequiredService<IObservationIngest>().IngestAsync(
            [IngestNode.Property(node.Devices[device].Id, node.Servers[0].ConnectionId, "open") with { Property = _lastAccess, Value = value, SourceTime = source }], Ct);
        result.Rejected.ShouldBeEmpty();
        return result;
    }

    [Fact]
    public async Task STA_I_005_Recovery_time_target()
    {
        // Scaled down ×10 for CI (spec STA §13): 2,500 devices, 100,000 records after the snapshot, target 6 s.
        const int Servers = 25;
        const int DoorsPerServer = 100;
        const int Rounds = 40;
        var (db, scope) = await PrepareAsync(nameof(STA_I_005_Recovery_time_target), logBytes: 512L * 1024 * 1024);
        Node first;
        await using (first = await StartLifeAsync(db, scope, seed: (n, c) => SeedAsync(n, c, Servers, DoorsPerServer)))
        {
            await IngestAsync(first, "closed");
            await WaitAppliedAsync(first);
            (await first.Services.GetRequiredService<Snapshotter>().SnapshotAsync(onWorkers: true, Ct)).ShouldBeTrue();
            string[] codes = ["open", "closed"];
            for (var round = 0; round < Rounds; round++)
            {
                await IngestAsync(first, codes[round % 2]);
            }

            await WaitAppliedAsync(first);
        }

        var started = Stopwatch.GetTimestamp();
        await using var second = await StartLifeAsync(db, scope, devices: first.Devices, servers: first.Servers);
        var elapsed = Stopwatch.GetElapsedTime(started);

        second.Reader.Get(first.Devices[0].Id.Value).Value.Properties[IngestNode.Position].Value.ShouldBe(WpValue.Enum("closed"));
        second.Logs.WithEventId(1701).ShouldHaveSingleItem();
        elapsed.ShouldBeLessThan(TimingLimits.For(TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public async Task CMD_I_007_Pending_commands_snapshot_persisted_and_restored()
    {
        var (db, scope) = await PrepareAsync(nameof(CMD_I_007_Pending_commands_snapshot_persisted_and_restored));
        Node first;
        Command pending;
        int partition;
        long checkpoint;
        await using (first = await StartLifeAsync(db, scope, seed: (n, c) => SeedAsync(n, c, servers: 1, doorsPerServer: 3), configure: AddCommandsParticipant))
        {
            await IngestAsync(first, "closed");
            await WaitAppliedAsync(first);
            var door = first.Devices[0].Id;
            partition = Partitioning.Of(door);
            pending = PendingCommand(door, TimeProvider.System.GetUtcNow());
            var processor = first.Services.GetRequiredService<CommandProcessor>();
            await first.Services.GetRequiredService<IPartitionDispatcher>().PostAsync(
                partition,
                _ =>
                {
                    processor.Store(partition).Put(pending, pending.RequestedAt);
                    return ValueTask.CompletedTask;
                },
                Ct);

            (await first.Services.GetRequiredService<Snapshotter>().SnapshotAsync(onWorkers: true, Ct)).ShouldBeTrue();

            // The checkpoint is per partition: the last record applied in the door's partition, not the node-wide maximum.
            checkpoint = await first.Services.GetRequiredService<IPartitionDispatcher>().InvokeAsync(
                partition,
                _ => ValueTask.FromResult(processor.Store(partition).Sequence),
                Ct);
            checkpoint.ShouldBeGreaterThan(0);
            (await CountAsync(db, $"SELECT count(*) FROM wp_state.items WHERE kind = 'command' AND key = '{pending.Id.Value}' AND partition = {partition}")).ShouldBe(1);
            (await CountAsync(db, $"SELECT max(sequence) FROM wp_state.checkpoints WHERE consumer = 'commands' AND partition = {partition}")).ShouldBe(checkpoint);
        }

        // A crash: no shutdown snapshot. The next life restores the pending store inside StateRestore.
        await using var second = await StartLifeAsync(db, scope, devices: first.Devices, servers: first.Servers, configure: AddCommandsParticipant);
        var restored = await second.Services.GetRequiredService<IPartitionDispatcher>().InvokeAsync(
            partition,
            _ => ValueTask.FromResult(second.Services.GetRequiredService<CommandProcessor>().Find(partition, pending.Id)),
            Ct);

        restored.ShouldNotBeNull();
        System.Text.Json.JsonSerializer.Serialize(restored, CommandRecordCodec.Json).ShouldBe(System.Text.Json.JsonSerializer.Serialize(pending, CommandRecordCodec.Json));
        second.Services.GetServices<IPartitionSubscriber>().Single(s => s.Name == "commands").GetRecoveryCheckpoint(partition)
            .ShouldBe(checkpoint);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EVT_I_010_A_restart_is_no_change_of_health(bool graceful)
    {
        var (db, scope) = await PrepareAsync(nameof(EVT_I_010_A_restart_is_no_change_of_health) + graceful);
        void Events(IServiceCollection services)
        {
            services.AddSingleton<IServerAvailability, StateServerAvailability>();
            services.AddSingleton<IPartitionSubscriber, HealthEventDeriver>();
        }

        async Task ReportAsync(Node node, IEnumerable<Device> devices, Connectivity connectivity, string? reason)
        {
            var result = await node.Services.GetRequiredService<IObservationIngest>().IngestAsync(
                [.. devices.Select(d => new Observation
                {
                    Id = Guid.CreateVersion7(),
                    Kind = ObservationKind.Health,
                    Device = d.Id,
                    Health = new HealthReport(connectivity, [], reason),
                    Connection = node.Servers[0].ConnectionId,
                })],
                Ct);
            result.Rejected.ShouldBeEmpty();
            await WaitAppliedAsync(node);
        }

        Node first;
        await using (first = await StartLifeAsync(db, scope, seed: (n, c) => SeedAsync(n, c, servers: 1, doorsPerServer: 20), configure: Events))
        {
            await ReportAsync(first, first.Devices, Connectivity.Offline, "timeout");
            if (graceful)
            {
                await first.StopGracefullyAsync();
            }
        }

        await using var second = await StartLifeAsync(db, scope, devices: first.Devices, servers: first.Servers, configure: Events);
        await ReportAsync(second, first.Devices.Take(10), Connectivity.Offline, "another reason");
        await ReportAsync(second, first.Devices.Skip(10), Connectivity.Online, null);

        var registry = second.Services.GetRequiredService<ILogRecordTypeRegistry>();
        var reader = second.Services.GetRequiredService<IEventLogReader>();
        var events = new List<EventRecordBody>();
        await foreach (var record in reader.ReadPartitionsAsync(
            Enumerable.Range(0, Partitioning.PartitionCount).ToHashSet(), 1, await reader.GetLastSequenceAsync(Ct), Ct))
        {
            if (record.Envelope.Kind == RecordKinds.Event)
            {
                events.Add(record.BodyAs<EventRecordBody>(registry));
            }
        }

        events.Count(e => e.Path == "health.wentOffline").ShouldBe(20);
        events.Where(e => e.Path == "health.cameOnline").Select(e => e.Payload.ContainsKey("downtime")).ShouldBe(Enumerable.Repeat(true, 10));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EVT_I_011_Devices_that_go_and_return_with_their_server_are_no_events_also_over_a_restart(bool graceful)
    {
        var (db, scope) = await PrepareAsync(nameof(EVT_I_011_Devices_that_go_and_return_with_their_server_are_no_events_also_over_a_restart) + graceful);
        static void Events(IServiceCollection services)
        {
            services.AddSingleton<IServerAvailability, StateServerAvailability>();
            services.AddSingleton<IPartitionSubscriber, HealthEventDeriver>();
        }

        Node first;
        await using (first = await StartLifeAsync(db, scope, seed: (n, c) => SeedAsync(n, c, servers: 1, doorsPerServer: 200), configure: Events))
        {
            await ReportAsync(first, Connectivity.Online, server: true, first.Devices);
            await ReportAsync(first, Connectivity.Offline, server: false, first.Devices.Take(1));
            await ReportAsync(first, Connectivity.Offline, server: true, []);
            await Eventually.UntilAsync(
                () => first.Devices.All(d => first.Reader.Get(d.Id.Value).Value.ServerUnavailable), TestTimeouts.Container, "the devices did not follow their server", ct: Ct);
            await ReportAsync(first, Connectivity.Offline, server: false, first.Devices.Take(100));
            await ReportAsync(first, Connectivity.Unknown, server: false, first.Devices.Skip(100));
            if (graceful)
            {
                await first.StopGracefullyAsync();
            }
        }

        // Everything returns at once: a device may be back before its partition has heard of the server.
        await using var second = await StartLifeAsync(db, scope, devices: first.Devices, servers: first.Servers, configure: Events);
        await ReportAsync(second, Connectivity.Online, server: true, second.Devices);

        var (server, told) = (first.Servers[0].Id, first.Devices[0].Id);
        var events = await EventsAsync(second);
        events.Where(e => e.Server == server).Select(e => e.Path).ShouldBe(["health.cameOnline", "health.wentOffline", "health.cameOnline"]);
        events.Where(e => e.Device == told).Select(e => e.Path).ShouldBe(["health.cameOnline", "health.wentOffline", "health.cameOnline"], "it was told before its server went");
        first.Devices.Index().Skip(1).Select(d => (Went: d.Index < 100 ? "offline" : "unknown", d.Item.Id, Events: string.Join(", ", events.Where(e => e.Device == d.Item.Id).Select(e => e.Path))))
            .Where(d => d.Events != "health.cameOnline").ShouldBeEmpty("only that they came online at the start");
        second.Services.GetRequiredService<IServerAvailability>().IsServerUnavailable(Guid.CreateVersion7()).ShouldBeNull("a device that was deleted");

        async Task ReportAsync(Node node, Connectivity connectivity, bool server, IEnumerable<Device> devices)
        {
            Observation Health(DeviceId? device) => new()
            {
                Id = Guid.CreateVersion7(),
                Kind = ObservationKind.Health,
                Device = device,
                Server = device is null ? node.Servers[0].Id : null,
                Health = new HealthReport(connectivity, [], null),
                Connection = node.Servers[0].ConnectionId,
            };
            var result = await node.Services.GetRequiredService<IObservationIngest>().IngestAsync([.. server ? [Health(null)] : Array.Empty<Observation>(), .. devices.Select(d => Health(d.Id))], Ct);
            result.Rejected.ShouldBeEmpty();
            await WaitAppliedAsync(node);
        }
    }

    private static async Task<List<(DeviceId? Device, ServerId? Server, string Path)>> EventsAsync(Node node)
    {
        var registry = node.Services.GetRequiredService<ILogRecordTypeRegistry>();
        var reader = node.Services.GetRequiredService<IEventLogReader>();
        List<(DeviceId?, ServerId?, string)> events = [];
        await foreach (var record in reader.ReadPartitionsAsync(Enumerable.Range(0, Partitioning.PartitionCount).ToHashSet(), 1, await reader.GetLastSequenceAsync(Ct), Ct))
        {
            if (record.Envelope.Kind == RecordKinds.Event)
            {
                events.Add((record.Envelope.Dev, record.Envelope.Srv, record.BodyAs<EventRecordBody>(registry).Path));
            }
        }

        return events;
    }

    /// <summary>The pending store of the commands module and its subscriber, without the dispatch side (CMD §6, STA §8.1).</summary>
    private static void AddCommandsParticipant(IServiceCollection services)
    {
        services.AddSingleton(new CommandsOptions());
        services.AddSingleton<CommandDirectory>();
        services.AddSingleton<CommandRecordCodec>();
        services.AddSingleton<CommandWaiters>();
        services.AddSingleton(_ => new CommandMetrics());
        services.AddSingleton<CommandProcessor>();
        services.AddSingleton<PendingCommandSnapshot>();
        services.AddSingleton<ISnapshotParticipant>(sp => sp.GetRequiredService<PendingCommandSnapshot>());
        services.AddSingleton<IPartitionSubscriber, CommandSubscriber>();
    }

    private static Command PendingCommand(DeviceId door, DateTimeOffset now)
    {
        var at = new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
        return new Command
        {
            Id = CommandId.New(),
            Target = door,
            Path = CommandPath.FromTrusted("openable.open"),
            Arguments = new Dictionary<string, WpValue>(),
            Issuer = new CommandIssuer.User(UserId.New(), SessionId.New(), Watchpoint.Identity.Contracts.ClientKind.Web, null),
            EffectiveRisk = Risk.Normal,
            Priority = CommandPriority.High,
            Timeout = TimeSpan.FromSeconds(10),
            ExpiresAt = at.AddMinutes(5),
            State = CommandState.Queued,
            RequestedAt = at,
            QueuedAt = at,
        };
    }

    private async Task<(PostgresDatabase Db, NatsScope Scope)> PrepareAsync(string test, long logBytes = 64L * 1024 * 1024)
    {
        await postgres.StartAsync(Ct);
        await nats.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync(test, Ct);
        _owned.Add(db);
        _logBytes = logBytes;
        return (db, nats.CreateScope(test));
    }

    /// <summary>One life of the node: build, migrate, optional seed, then state restore → pipeline recovery → workers (→ periodic snapshots).</summary>
    private async Task<Node> StartLifeAsync(
        PostgresDatabase db,
        NatsScope scope,
        Func<ServiceProvider, ConnectionId[], Task<(List<Server> Servers, List<Device> Devices)>>? seed = null,
        string? snapshotInterval = null,
        List<Device>? devices = null,
        List<Server>? servers = null,
        Action<IServiceCollection>? configure = null)
    {
        var cs = new NpgsqlConnectionStringBuilder(db.ConnectionString);
        var settings = new Dictionary<string, string?>
        {
            ["Database:Databases:default:Host"] = cs.Host,
            ["Database:Databases:default:Port"] = cs.Port.ToString(CultureInfo.InvariantCulture),
            ["Database:Databases:default:Name"] = cs.Database,
            ["Database:Databases:default:Username"] = cs.Username,
            ["Database:Databases:default:PasswordDev"] = cs.Password,
            ["Database:Databases:default:Tls"] = "Disable",
            ["Database:AllowInsecureRemote"] = "true",
        };
        if (snapshotInterval is not null)
        {
            settings["State:SnapshotInterval"] = snapshotInterval;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var logs = new Watchpoint.Testing.Logging.LogCollector();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Debug));
        services.AddWatchpointStorage(configuration, isDevelopment: true);
        services.AddPostgresStorage();
        services.AddWatchpointModel();
        services.AddWatchpointRegistry(SiteId.New());
        services.AddSingleton(new EventLogEndpoint(nats.Url, null));
        services.AddPipeline(PipelineNode.OptionsFor(scope, _logBytes));
        services.AddWatchpointState(configuration);
        configure?.Invoke(services);
        var provider = services.BuildServiceProvider();
        var node = new Node(provider, logs);
        await provider.GetRequiredService<IStorageStartup>().MigrateAsync(Ct);
        await RegistryModule.LoadAsync(provider, Ct);
        await provider.GetRequiredService<IEventLogSetup>().EnsureStreamsAsync(Ct);
        if (seed is not null)
        {
            var connections = Enumerable.Range(0, 25).Select(_ => ConnectionId.New()).ToArray();
            (node.Servers, node.Devices) = await seed(provider, connections);
        }
        else
        {
            node.Servers = servers!;
            node.Devices = devices!;
        }

        await node.Lifecycle.RestoreAsync(Ct);
        await node.PipelineLifecycle.RecoverAsync(Ct);
        await node.PipelineLifecycle.StartAsync(Ct);
        if (snapshotInterval is not null)
        {
            node.Lifecycle.StartSnapshots();
        }

        return node;
    }

    /// <summary>Site, root location, <paramref name="servers"/> servers (one connection each) with <paramref name="doorsPerServer"/> doors.</summary>
    private static async Task<(List<Server>, List<Device>)> SeedAsync(ServiceProvider node, ConnectionId[] connections, int servers, int doorsPerServer, string type = "ac.door")
    {
        var writer = node.GetRequiredService<IRegistryWriter>();
        var rootId = LocationId.New();
        var version = SemVersion.Parse("1.0.0").Value;
        var site = new Site(SiteId.New(), new LocalizedName("Main Site", new Dictionary<string, string>()), "UTC", 0);
        var root = new Location(rootId, null, new LocalizedName("Root", new Dictionary<string, string>()), LocationKind.Site, "", 0, null, null, null, 0, 0);
        await ApplyAsync(writer, [new RegistryChange.UpdateSite(site), new RegistryChange.UpsertLocation(root)]);
        var serverList = new List<Server>();
        var deviceList = new List<Device>();
        for (var s = 0; s < servers; s++)
        {
            var server = new Server(
                ServerId.New(), new TypeRef(TypeId.FromTrusted("generic.server"), version), connections[s], null, $"srv-{s}", null, $"Server {s}", rootId, [],
                new Dictionary<string, WpValue>(), true, false, 0);
            await ApplyAsync(writer, [new RegistryChange.UpsertServer(server)]);
            serverList.Add(server);
            var doors = Enumerable.Range(0, doorsPerServer).Select(i => new Device(
                DeviceId.New(), new TypeRef(TypeId.FromTrusted(type), version), server.Id, null, $"door-{s}-{i}", null, $"Door {s}.{i}", rootId, [],
                new Dictionary<string, WpValue>(), new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(), null, true, false, false,
                DateTimeOffset.UtcNow, 0)).ToList();
            await ApplyAsync(writer, [.. doors.Select(d => new RegistryChange.UpsertDevice(d))]);
            deviceList.AddRange(doors);
        }

        return (serverList, deviceList);
    }

    private static async Task ApplyAsync(IRegistryWriter writer, RegistryChange[] changes)
    {
        var applied = await writer.ApplyAsync(new RegistryChangeBatch(changes), _context, Ct);
        applied.IsSuccess.ShouldBeTrue(applied.IsSuccess ? null : applied.Error.Code.Value + " " + applied.Error.DeveloperDetail);
    }

    /// <summary>Every device (or the first <paramref name="take"/>) reports a position; one batch per connection.</summary>
    private static async Task IngestAsync(Node node, string code, int? take = null)
    {
        var ingest = node.Services.GetRequiredService<IObservationIngest>();
        var connectionOf = node.Servers.ToDictionary(s => s.Id, s => s.ConnectionId);
        var targets = (take is { } n ? node.Devices.Take(n) : node.Devices).ToList();
        foreach (var group in targets.GroupBy(d => connectionOf[d.ServerId]))
        {
            var result = await ingest.IngestAsync([.. group.Select(d => IngestNode.Property(d.Id, group.Key, code))], Ct);
            result.Rejected.ShouldBeEmpty();
        }
    }

    /// <summary>Waits until the state applied every record the log holds (the workers apply after the append).</summary>
    private static async Task WaitAppliedAsync(Node node)
    {
        var last = await node.Services.GetRequiredService<IEventLogReader>().GetLastSequenceAsync(Ct);
        await Eventually.UntilAsync(() => node.Reader.CurrentSequence >= last, TestTimeouts.Container, "the state did not apply every record", ct: Ct);
    }

    private static async Task<long> CountAsync(PostgresDatabase db, string sql)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), CultureInfo.InvariantCulture);
    }

    /// <summary>The states of every seeded entity as §7.1 JSON, without the times derived at recovery.</summary>
    private static List<string> Normalised(Node node) =>
        [.. node.Servers.Select(s => s.Id.Value).Concat(node.Devices.Select(d => d.Id.Value))
            .Select(id => Canonical(System.Text.Json.Nodes.JsonNode.Parse(DeviceStateJson.ToJson(node.Reader.Get(id).Value with { UpdatedAt = default }, null)))!.ToJsonString())];

    /// <summary>The JSON with the members of every object sorted, so that the order of a dictionary does not matter.</summary>
    private static System.Text.Json.Nodes.JsonNode? Canonical(System.Text.Json.Nodes.JsonNode? node) => node switch
    {
        System.Text.Json.Nodes.JsonObject o => new System.Text.Json.Nodes.JsonObject(
            o.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => KeyValuePair.Create(kv.Key, Canonical(kv.Value)))),
        System.Text.Json.Nodes.JsonArray a => new System.Text.Json.Nodes.JsonArray([.. a.Select(Canonical)]),
        _ => node?.DeepClone(),
    };

    private sealed class SiteLimit : IPersonalDataLimit
    {
        public TimeSpan? Limit { get; set; }
    }

    private sealed class Node(ServiceProvider services, Watchpoint.Testing.Logging.LogCollector logs) : IAsyncDisposable
    {
        public ServiceProvider Services { get; } = services;

        public Watchpoint.Testing.Logging.LogCollector Logs { get; } = logs;

        public List<Server> Servers { get; set; } = [];

        public List<Device> Devices { get; set; } = [];

        public IStateLifecycle Lifecycle => Services.GetRequiredService<IStateLifecycle>();

        public IPipelineLifecycle PipelineLifecycle => Services.GetRequiredService<IPipelineLifecycle>();

        public IStateReader Reader => Services.GetRequiredService<IStateReader>();

        /// <summary>The host's shutdown order: the workers drain (phase Runtime), then the final snapshot (phase Recovery).</summary>
        public async Task StopGracefullyAsync()
        {
            await PipelineLifecycle.StopAsync(Ct);
            await Lifecycle.StopAsync(Ct);
        }

        public async ValueTask DisposeAsync()
        {
            await Services.DisposeAsync();
            Logs.Dispose();
        }
    }
}
