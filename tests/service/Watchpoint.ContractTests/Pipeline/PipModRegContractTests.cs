using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Pipeline;

/// <summary>PIP ↔ MOD, REG (integration matrix §2.5): ingest validates with the real model and resolves targets in the real registry.</summary>
[Trait("layer", "C")]
[Trait("spec", "PIP")]
public sealed class PipModRegContractTests(PostgresContainerFixture postgres)
{
    private static readonly PropertyPath _position = PropertyPath.FromTrusted("doorPosition.position");
    private static readonly PropertyPath _measured = PropertyPath.FromTrusted("measurement.value");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The simulator (dev seed: 20 doors, 2 areas of 5 zones, office profile) reports through IRT into the real ingest;
    /// a decorator records every batch and its result. Every observation must pass MOD's validation.
    /// </summary>
    [Fact]
    public async Task X_PIP_MOD_C_001_Every_property_value_the_simulator_produces_passes_model_validation()
    {
        var recorder = new IngestRecorder();
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_PIP_MOD_C_001_Every_property_value_the_simulator_produces_passes_model_validation), Ct,
            new ContractNodeOptions { After = s => s.Decorate<IObservationIngest>((inner, sp) => recorder.Wrap(inner, sp.GetRequiredService<IRegistryReader>())) });
        var registry = node.Get<IRegistryReader>();
        var catalog = node.Get<ITypeCatalog>();

        // Every simulated device with properties has reported at least once (its initial state after the import), and
        // some changes; health observations (e.g. a reader's batteryLow fault) go through the same validation.
        IReadOnlyList<Device> devices = [];
        try
        {
            await Eventually.UntilAsync(() =>
            {
                devices = registry.QueryDevices(new DeviceQuery(), new Watchpoint.Kernel.Paging.PageRequest(500)).Items;
                // Readers have no property (C-SIM §6: their access events go to the door); every other device reports.
                var reporting = devices.Where(d => d.Type.Id.Value != "ac.reader").ToList();
                return reporting.Count > 0 && reporting.All(d => recorder.Devices.ContainsKey(d.Id)) && recorder.Observations > reporting.Count;
            }, TestTimeouts.Container * 3, "every simulated device reported", ct: Ct);
        }
        catch (Watchpoint.Testing.TestAssertionException ex)
        {
            var silent = devices.Where(d => d.Type.Id.Value != "ac.reader" && !recorder.Devices.ContainsKey(d.Id)).GroupBy(d => d.Type.Id.Value).Select(g => $"{g.Key}×{g.Count()}");
            throw new Watchpoint.Testing.TestAssertionException(
                $"{ex.Message} {devices.Count} devices, {recorder.Devices.Count} reported, {recorder.Observations} observations; silent: {string.Join(", ", silent)}; rejected: {string.Join("; ", recorder.Rejected.Take(5))}. {node.Problems()}");
        }

        recorder.Rejected.ShouldBeEmpty();
        var paths = recorder.Paths.Keys.ToList();
        paths.Count.ShouldBeGreaterThan(3, "the simulator reports several kinds of properties");

        // Round trip: each distinct value the simulator produced is accepted by MOD for its property.
        var validator = node.Get<IValueValidator>();
        foreach (var ((typeRef, path), values) in recorder.Values)
        {
            var property = catalog.Get(typeRef).Value.Properties[path];
            foreach (var value in values.Keys)
            {
                var validated = validator.ValidateProperty(property, value);
                validated.IsSuccess.ShouldBeTrue($"{typeRef.Id} {path} = {value}: {(validated.IsSuccess ? null : validated.Error.Code.Value)}");
                // Normalisation (e.g. an enum code sent as a string) is stable: the stored form validates to itself.
                var again = validator.ValidateProperty(property, validated.Value);
                again.IsSuccess.ShouldBeTrue();
                again.Value.ShouldBe(validated.Value, $"{typeRef.Id} {path} = {value}");
            }
        }
    }

    [Fact]
    public async Task X_PIP_MOD_C_002_Fahrenheit_reported_for_a_Celsius_analog_is_stored_converted()
    {
        await using var node = await StartAsync(nameof(X_PIP_MOD_C_002_Fahrenheit_reported_for_a_Celsius_analog_is_stored_converted));
        var (connection, server) = await ServerAsync(node);
        var analog = Builders.Device(server.Id, node.Get<IRegistryReader>().Root(), "generic.analog-input",
            attributes: new Dictionary<string, WpValue> { ["unit"] = WpValue.String("Cel") });
        await node.ApplyAsync(new RegistryChange.UpsertDevice(analog));

        var result = await IngestAsync(node, Observe(analog.Id, connection, _measured, WpValue.Decimal(212m)) with { ReportedUnit = "[degF]" });
        result.Rejected.ShouldBeEmpty();
        var stored = await StatePropertyAsync(node, analog.Id, _measured);
        stored.AsDecimal().ShouldBe(100m);

        var log = (await node.ReadLogAsync(Ct)).Where(r => r.Envelope.Dev == analog.Id && r.Envelope.Kind == RecordKinds.Property).ToList();
        log.Single().BodyAs<PropertyRecordBody>(node.Get<ILogRecordTypeRegistry>()).Value.AsDecimal().ShouldBe(100m, "the log stores the converted value");
    }

    [Fact]
    public async Task X_PIP_REG_C_001_Observation_for_a_disabled_device_is_dropped_and_accepted_again_once_enabled()
    {
        await using var node = await StartAsync(nameof(X_PIP_REG_C_001_Observation_for_a_disabled_device_is_dropped_and_accepted_again_once_enabled));
        var (connection, server) = await ServerAsync(node);
        var door = Builders.Device(server.Id, node.Get<IRegistryReader>().Root());
        await node.ApplyAsync(new RegistryChange.UpsertDevice(door));

        await node.ApplyAsync(new RegistryChange.PatchDevice(door.Id, new DevicePatch(Enabled: false)));
        var dropped = await IngestAsync(node, Observe(door.Id, connection, _position, WpValue.Enum("open")));
        dropped.Rejected.ShouldBeEmpty("dropped silently, not an error");
        dropped.Accepted.ShouldBe(0);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, Ct);
        (await node.ReadLogAsync(Ct)).ShouldNotContain(r => r.Envelope.Dev == door.Id && r.Envelope.Kind == RecordKinds.Property);

        await node.ApplyAsync(new RegistryChange.PatchDevice(door.Id, new DevicePatch(Enabled: true)));
        var accepted = await IngestAsync(node, Observe(door.Id, connection, _position, WpValue.Enum("open")));
        accepted.Accepted.ShouldBe(1);
        (await StatePropertyAsync(node, door.Id, _position)).AsEnum().ShouldBe("open");
    }

    [Fact]
    public async Task X_PIP_REG_C_002_Observations_from_the_old_connection_are_foreign_after_a_move()
    {
        await using var node = await StartAsync(nameof(X_PIP_REG_C_002_Observations_from_the_old_connection_are_foreign_after_a_move));
        var (oldConnection, oldServer) = await ServerAsync(node);
        var (newConnection, newServer) = await ServerAsync(node);
        var door = Builders.Device(oldServer.Id, node.Get<IRegistryReader>().Root());
        await node.ApplyAsync(new RegistryChange.UpsertDevice(door));
        (await IngestAsync(node, Observe(door.Id, oldConnection, _position, WpValue.Enum("open")))).Accepted.ShouldBe(1);

        var moved = node.Get<IRegistryReader>().GetDevice(door.Id).Value with { ServerId = newServer.Id };
        await node.ApplyAsync(new RegistryChange.UpsertDevice(moved, moved.Version));

        var foreign = await IngestAsync(node, Observe(door.Id, oldConnection, _position, WpValue.Enum("closed")));
        foreign.Rejected.Single().Error.Code.Value.ShouldBe("pipeline.target.foreign");
        (await IngestAsync(node, Observe(door.Id, newConnection, _position, WpValue.Enum("closed")))).Accepted.ShouldBe(1);
        (await StatePropertyAsync(node, door.Id, _position, "closed")).AsEnum().ShouldBe("closed");
    }

    /// <summary>
    /// PIP's subscribers enrich each record from REG (<c>GetEnrichment</c>, REG §7.2) as they apply it — History and Events
    /// do. A test subscriber does the same: the first record after a location rename carries the new name and path.
    /// </summary>
    [Fact]
    public async Task X_PIP_REG_C_003_Enrichment_after_a_location_rename_reflects_the_new_path_on_the_next_record()
    {
        var subscriber = new EnrichingSubscriber();
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_PIP_REG_C_003_Enrichment_after_a_location_rename_reflects_the_new_path_on_the_next_record), Ct,
            new ContractNodeOptions { Seed = false, Services = s => s.AddSingleton<IPartitionSubscriber>(sp => subscriber.Attach(sp.GetRequiredService<IRegistryReader>())) });
        var registry = node.Get<IRegistryReader>();
        var (connection, server) = await ServerAsync(node);
        var building = Builders.Location(registry.Root(), "Building A");
        var floor = Builders.Location(building.Id, "Floor 0");
        await node.ApplyAsync(new RegistryChange.UpsertLocation(building), new RegistryChange.UpsertLocation(floor));
        var door = Builders.Device(server.Id, floor.Id);
        await node.ApplyAsync(new RegistryChange.UpsertDevice(door));

        await IngestAsync(node, Observe(door.Id, connection, _position, WpValue.Enum("open")));
        var before = await subscriber.NextAsync(door.Id);
        before.LocationNames.ShouldContain("Building A");

        var current = registry.GetLocation(building.Id).Value;
        await node.ApplyAsync(new RegistryChange.UpsertLocation(current with { Name = LocalizedName.Of("Building North") }, current.Version));
        await IngestAsync(node, Observe(door.Id, connection, _position, WpValue.Enum("closed")));
        var after = await subscriber.NextAsync(door.Id);
        after.LocationNames.ShouldContain("Building North");
        after.LocationNames.ShouldNotContain("Building A");
        after.LocationPath.ShouldBe(registry.GetLocation(floor.Id).Value.Path);
        after.LocationId.ShouldBe(floor.Id);
    }

    private Task<ContractNode> StartAsync(string name) => ContractNode.StartAsync(postgres, name, Ct, new ContractNodeOptions { Seed = false });

    private static async Task<(ConnectionId Connection, Server Server)> ServerAsync(ContractNode node)
    {
        var connection = ConnectionId.New();
        var server = Builders.Server(node.Get<IRegistryReader>().Root(), connection);
        await node.ApplyAsync(new RegistryChange.UpsertServer(server));
        return (connection, server);
    }

    private static Observation Observe(DeviceId device, ConnectionId connection, PropertyPath path, WpValue value) => new()
    {
        Id = Guid.CreateVersion7(),
        Kind = ObservationKind.Property,
        Device = device,
        Property = path,
        Value = value,
        Connection = connection,
    };

    private static async Task<IngestResult> IngestAsync(ContractNode node, Observation observation) =>
        await node.Get<IObservationIngest>().IngestAsync([observation], Ct);

    private static async Task<WpValue> StatePropertyAsync(ContractNode node, DeviceId device, PropertyPath path, string? expected = null)
    {
        var states = node.Get<IStateReader>();
        WpValue? found = null;
        await Eventually.UntilAsync(() =>
        {
            found = states.Get(device.Value).TryGetValue(out var state, out _) && state.Properties.TryGetValue(path, out var p) ? p.Value : null;
            return found is { } v && (expected is null || (v.Kind == WpValueKind.Enum && v.AsEnum() == expected));
        }, TestTimeouts.Container, $"STA has {path} of the device", ct: Ct);
        return found!.Value;
    }

    /// <summary>Records what reaches the ingest: values per (type, property), devices, rejections.</summary>
    private sealed class IngestRecorder
    {
        private IRegistryReader? _registry;
        private int _observations;

        public ConcurrentDictionary<DeviceId, bool> Devices { get; } = new();

        public ConcurrentDictionary<PropertyPath, bool> Paths { get; } = new();

        public ConcurrentDictionary<(TypeRef, PropertyPath), ConcurrentDictionary<WpValue, bool>> Values { get; } = new();

        public ConcurrentBag<string> Rejected { get; } = [];

        public int Observations => Volatile.Read(ref _observations);

        public IObservationIngest Wrap(IObservationIngest inner, IRegistryReader registry)
        {
            _registry = registry;
            return new Recording(inner, this);
        }

        private sealed class Recording(IObservationIngest inner, IngestRecorder recorder) : IObservationIngest
        {
            public async ValueTask<IngestResult> IngestAsync(IReadOnlyList<Observation> batch, CancellationToken ct)
            {
                var result = await inner.IngestAsync(batch, ct);
                recorder.Record(batch, result);
                return result;
            }
        }

        private void Record(IReadOnlyList<Observation> batch, IngestResult result)
        {
            foreach (var rejected in result.Rejected)
            {
                var observation = batch.First(o => o.Id == rejected.ObservationId);
                Rejected.Add($"{observation.Device} {observation.Property}={observation.Value}: {rejected.Error.Code.Value}");
            }

            foreach (var o in batch.Where(o => o.Kind == ObservationKind.Property && o.Device is not null && o.Property is not null))
            {
                Interlocked.Increment(ref _observations);
                Devices[o.Device!.Value] = true;
                Paths[o.Property!.Value] = true;
                if (_registry?.GetDevice(o.Device.Value).TryGetValue(out var device, out _) == true)
                {
                    Values.GetOrAdd((device.Type, o.Property.Value), _ => new())[o.Value] = true;
                }
            }
        }
    }

    /// <summary>A partition subscriber that enriches every property record from REG, as History and Events do.</summary>
    private sealed class EnrichingSubscriber : IPartitionSubscriber
    {
        private readonly ConcurrentQueue<(DeviceId Device, DeviceEnrichment Enrichment)> _seen = new();
        private IRegistryReader _registry = null!;

        public int Order => 900;

        public string Name => "contract-enrichment";

        public EnrichingSubscriber Attach(IRegistryReader registry)
        {
            _registry = registry;
            return this;
        }

        public void OnRecords(PartitionContext context, IReadOnlyList<LogRecord> records)
        {
            foreach (var record in records.Where(r => r.Envelope.Kind == RecordKinds.Property && r.Envelope.Dev is not null))
            {
                _seen.Enqueue((record.Envelope.Dev!.Value, _registry.GetEnrichment(record.Envelope.Dev.Value)));
            }
        }

        public async Task<DeviceEnrichment> NextAsync(DeviceId device)
        {
            DeviceEnrichment? next = null;
            await Eventually.UntilAsync(() =>
            {
                while (_seen.TryDequeue(out var item))
                {
                    if (item.Device == device)
                    {
                        next = item.Enrichment;
                        return true;
                    }
                }

                return false;
            }, TestTimeouts.Container, "the subscriber received the record", ct: Ct);
            return next!;
        }
    }
}
