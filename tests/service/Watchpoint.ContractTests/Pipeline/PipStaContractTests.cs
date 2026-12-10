using System.Diagnostics;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.ContractTests.Integrations;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.State.Internal;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Pipeline;

/// <summary>PIP ↔ STA (integration matrix §2.6): STA as the pipeline's subscriber, and its recovery from snapshot + log.</summary>
[Trait("layer", "C")]
[Trait("spec", "STA")]
public sealed class PipStaContractTests(PostgresContainerFixture postgres)
{
    private static readonly PropertyPath Position = PropertyPath.FromTrusted("doorPosition.position");
    private static readonly PropertyPath Measured = PropertyPath.FromTrusted("measurement.value");
    private static readonly PropertyPath Pulse = PropertyPath.FromTrusted("vendor.meterPulse.state");
    private static readonly string[] _positions = ["closed", "open", "heldOpen", "forced"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task X_PIP_STA_C_001_Records_applied_in_partition_order_and_STA_sequence_is_the_last_applied()
    {
        await using var node = await StartAsync(nameof(X_PIP_STA_C_001_Records_applied_in_partition_order_and_STA_sequence_is_the_last_applied));
        var site = await SiteAsync(node, doors: 100, analogs: 0);
        var random = new Random(1);

        // 20 rounds over every door, one batch per round: many records per device and partition.
        for (var round = 0; round < 20; round++)
        {
            await IngestAsync(node, [.. site.Doors.Select(d => Observe(d.Id, site.Connection, Position, WpValue.Enum(_positions[random.Next(_positions.Length)])))]);
        }

        var last = await WaitAppliedAsync(node);
        node.Get<IStateReader>().CurrentSequence.ShouldBe(last);

        // Each device holds the value of its last record, with that record's sequence.
        var types = node.Get<ILogRecordTypeRegistry>();
        var lastRecords = (await node.ReadLogAsync(Ct))
            .Where(r => r.Envelope.Kind == RecordKinds.Property)
            .GroupBy(r => r.Envelope.Dev!.Value)
            .ToDictionary(g => g.Key, g => g.MaxBy(r => r.Sequence)!);
        lastRecords.Count.ShouldBe(site.Doors.Count);
        foreach (var door in site.Doors)
        {
            var property = node.Get<IStateReader>().Get(door.Id.Value).Value.Properties[Position];
            var record = lastRecords[door.Id];
            property.Sequence.ShouldBe(record.Sequence);
            property.Value.ShouldBe(record.BodyAs<PropertyRecordBody>(types).Value);
        }
    }

    /// <summary>
    /// A randomised run of 10,000 observations. Half of it is covered by a snapshot, the rest only by the log;
    /// the node then crashes (no final snapshot). Snapshot + replay must rebuild exactly the state of the uninterrupted run.
    /// </summary>
    [Fact]
    public async Task X_PIP_STA_C_002_Recovery_from_snapshot_and_log_replay_equals_the_uninterrupted_run()
    {
        await using var node = await StartAsync(nameof(X_PIP_STA_C_002_Recovery_from_snapshot_and_log_replay_equals_the_uninterrupted_run),
            new Dictionary<string, string?> { ["State:SnapshotInterval"] = "PT5M" });
        var site = await SiteAsync(node, doors: 200, analogs: 50);
        var random = new Random(42);
        var last = new Dictionary<string, string>();

        await IngestAsync(node, [.. Random(site, random, 5_000, last)]);
        var half = await WaitAppliedAsync(node);
        half.ShouldBePositive();

        // The interval is long so that the timer never fires during the test: the one snapshot is taken here, on the
        // partition workers, exactly as the periodic loop takes it.
        (await node.Get<Snapshotter>().SnapshotAsync(onWorkers: true, Ct)).ShouldBeTrue();
        node.Get<Snapshotter>().Lag.ShouldBe(0);

        await IngestAsync(node, [.. Random(site, random, 5_000, last)]);
        var end = await WaitAppliedAsync(node);
        var uninterrupted = Normalised(node, site);
        var checkpoint = await MaxCheckpointAsync(node);
        await node.CrashAsync(Ct);
        checkpoint.ShouldBeLessThan(end, "the second half must come back from the log, not from a snapshot");

        await node.StartAgainAsync(Ct);
        await Eventually.UntilAsync(() => node.Get<IStateLifecycle>().Recovered && node.Get<IStateReader>().CurrentSequence >= end,
            TestTimeouts.Container, "STA recovered", ct: Ct);
        var recovered = Normalised(node, site);
        recovered.Count.ShouldBe(uninterrupted.Count);
        for (var i = 0; i < uninterrupted.Count; i++)
        {
            recovered[i].ShouldBe(uninterrupted[i]);
        }
    }

    [Fact]
    public async Task X_PIP_STA_C_003_Last_value_cache_filled_from_STA_after_recovery()
    {
        await using var node = await StartAsync(nameof(X_PIP_STA_C_003_Last_value_cache_filled_from_STA_after_recovery));
        var site = await SiteAsync(node, doors: 10, analogs: 0);
        await IngestAsync(node, [.. site.Doors.Select(d => Observe(d.Id, site.Connection, Position, WpValue.Enum("open")))]);
        var before = await WaitAppliedAsync(node);
        await node.CrashAsync(Ct);
        await node.StartAgainAsync(Ct);
        await Eventually.UntilAsync(() => node.Get<IStateLifecycle>().Recovered, TestTimeouts.Container, "STA recovered", ct: Ct);

        // The first observation after the restart repeats the value: unchanged, no record.
        var repeated = await node.Get<IObservationIngest>().IngestAsync(
            [.. site.Doors.Select(d => Observe(d.Id, site.Connection, Position, WpValue.Enum("open")))], Ct);
        repeated.Unchanged.ShouldBe(site.Doors.Count);
        repeated.Accepted.ShouldBe(0);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, Ct);
        (await node.Get<IEventLogReader>().GetLastSequenceAsync(Ct)).ShouldBe(before);

        // A real change is still recorded.
        (await node.Get<IObservationIngest>().IngestAsync([Observe(site.Doors[0].Id, site.Connection, Position, WpValue.Enum("closed"))], Ct)).Accepted.ShouldBe(1);
    }

    [Fact]
    public async Task X_PIP_STA_C_004_Server_health_change_reaches_devices_in_other_partitions_with_consistent_aggregates()
    {
        await using var node = await StartAsync(nameof(X_PIP_STA_C_004_Server_health_change_reaches_devices_in_other_partitions_with_consistent_aggregates));
        var site = await SiteAsync(node, doors: 64, analogs: 0);
        site.Doors.Select(d => Partitioning.Of(d.Id)).Distinct().Count(p => p != Partitioning.Of(site.Server.Id)).ShouldBeGreaterThan(8);
        await IngestAsync(node, [.. site.Doors.Select((d, i) => Observe(d.Id, site.Connection, Position, WpValue.Enum(i % 4 == 0 ? "open" : "closed")))]);
        await WaitAppliedAsync(node);
        var states = node.Get<IStateReader>();
        await ConsistentAggregatesAsync(node, site);

        await IngestAsync(node, [new Observation
        {
            Id = Guid.CreateVersion7(),
            Kind = ObservationKind.Health,
            Server = site.Server.Id,
            Health = new HealthReport(Connectivity.Offline, [], "contract"),
            Connection = site.Connection,
        }]);
        await Eventually.UntilAsync(() => site.Doors.All(d => states.Get(d.Id.Value).Value.ServerUnavailable), TestTimeouts.Container,
            "every device of the server is server-unavailable", ct: Ct);
        await ConsistentAggregatesAsync(node, site);

        await IngestAsync(node, [new Observation
        {
            Id = Guid.CreateVersion7(),
            Kind = ObservationKind.Health,
            Server = site.Server.Id,
            Health = new HealthReport(Connectivity.Online, [], "contract"),
            Connection = site.Connection,
        }]);
        await Eventually.UntilAsync(() => site.Doors.All(d => !states.Get(d.Id.Value).Value.ServerUnavailable), TestTimeouts.Container,
            "the devices are available again", ct: Ct);
        await ConsistentAggregatesAsync(node, site);
    }

    /// <summary>A property with <c>staleAfter</c> PT2S (package capability), real clock: stale after ~2 s without news, fresh again on a touch.</summary>
    [Fact]
    public async Task X_PIP_STA_C_005_Staleness_through_OnTick_with_real_timing()
    {
        await using var node = await StartAsync(nameof(X_PIP_STA_C_005_Staleness_through_OnTick_with_real_timing));
        await MeterPackage.InstallAsync(node, MeterPackage.Package("1.0.0", "1.0.0", pulse: true));
        await Watchpoint.ContractTests.Registry.RegModContractTests.WaitTypeAsync(node, MeterPackage.PulseType, "1.0.0");
        var connection = ConnectionId.New();
        var root = node.Get<IRegistryReader>().Root();
        var server = Builders.Server(root, connection);
        var pulse = Builders.Device(server.Id, root, MeterPackage.PulseType);
        await node.ApplyAsync(new RegistryChange.UpsertServer(server), new RegistryChange.UpsertDevice(pulse));
        var states = node.Get<IStateReader>();
        Quality QualityOf() => states.Get(pulse.Id.Value).Value.Properties.TryGetValue(Pulse, out var p) ? p.Quality : Quality.Bad;

        await IngestAsync(node, [Observe(pulse.Id, connection, Pulse, WpValue.Enum("on"))]);
        await WaitAppliedAsync(node);
        var reported = Stopwatch.StartNew();
        QualityOf().ShouldBe(Quality.Good);

        await Eventually.UntilAsync(() => QualityOf() == Quality.Stale, TimingLimits.For(TimeSpan.FromSeconds(5), TestTimeouts.Container),
            "the property turns stale", pollInterval: TimeSpan.FromMilliseconds(50), ct: Ct);
        reported.Elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1.9), "not before staleAfter");
        states.Get(pulse.Id.Value).Value.Summary.State.ShouldBe(OverallState.Unknown, "a stale primary value makes the state unknown");

        // The same value again (unchanged → a touch, no record) refreshes it.
        await IngestAsync(node, [Observe(pulse.Id, connection, Pulse, WpValue.Enum("on"))]);
        await Eventually.UntilAsync(() => QualityOf() == Quality.Good, TestTimeouts.Container, "a touch restores the quality", ct: Ct);
    }

    private Task<ContractNode> StartAsync(string name, IReadOnlyDictionary<string, string?>? settings = null) =>
        ContractNode.StartAsync(postgres, name, Ct, new ContractNodeOptions { Seed = false, Settings = settings ?? new Dictionary<string, string?>() });

    private sealed record TestSite(ConnectionId Connection, Server Server, List<Device> Doors, List<Device> Analogs);

    private static async Task<TestSite> SiteAsync(ContractNode node, int doors, int analogs)
    {
        var connection = ConnectionId.New();
        var root = node.Get<IRegistryReader>().Root();
        var server = Builders.Server(root, connection);
        var doorList = Enumerable.Range(0, doors).Select(i => Builders.Device(server.Id, root, nativeId: "door-" + i)).ToList();
        var analogList = Enumerable.Range(0, analogs).Select(i => Builders.Device(server.Id, root, "generic.analog-input", nativeId: "ana-" + i)).ToList();
        await node.ApplyAsync([new RegistryChange.UpsertServer(server), .. doorList.Concat(analogList).Select(d => new RegistryChange.UpsertDevice(d))]);
        return new TestSite(connection, server, doorList, analogList);
    }

    /// <summary>
    /// A random run in which every observation changes its target (property value or health): touches are not logged
    /// (PIP §7.2), so the freshness they refresh alone cannot come back from the log and is left out of this row.
    /// </summary>
    private static IEnumerable<Observation> Random(TestSite site, Random random, int count, Dictionary<string, string> last)
    {
        var produced = 0;
        while (produced < count)
        {
            Observation observation;
            string key;
            string value;
            if (site.Analogs.Count > 0 && random.Next(5) == 0)
            {
                var device = site.Analogs[random.Next(site.Analogs.Count)].Id;
                var number = Math.Round((decimal)(random.NextDouble() * 100), 2);
                (key, value) = ($"{device}/m", number.ToString(System.Globalization.CultureInfo.InvariantCulture));
                observation = Observe(device, site.Connection, Measured, WpValue.Decimal(number));
            }
            else if (random.Next(20) == 0)
            {
                var device = site.Doors[random.Next(site.Doors.Count)].Id;
                var connectivity = random.Next(3) == 0 ? Connectivity.Offline : Connectivity.Online;
                string[] faults = random.Next(4) == 0 ? ["tamper"] : [];
                (key, value) = ($"{device}/h", $"{connectivity}/{string.Join(',', faults)}");
                observation = new Observation
                {
                    Id = Guid.CreateVersion7(),
                    Kind = ObservationKind.Health,
                    Device = device,
                    Health = new HealthReport(connectivity, faults, null),
                    Connection = site.Connection,
                };
            }
            else
            {
                var device = site.Doors[random.Next(site.Doors.Count)].Id;
                var position = _positions[random.Next(_positions.Length)];
                (key, value) = ($"{device}/p", position);
                observation = Observe(device, site.Connection, Position, WpValue.Enum(position));
            }

            if (last.GetValueOrDefault(key) == value)
            {
                continue;
            }

            last[key] = value;
            produced++;
            yield return observation;
        }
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

    private static async Task IngestAsync(ContractNode node, IReadOnlyList<Observation> observations)
    {
        foreach (var batch in observations.Chunk(IngestLimits.MaxBatchSize))
        {
            var result = await node.Get<IObservationIngest>().IngestAsync(batch, Ct);
            result.Rejected.ShouldBeEmpty(string.Join(", ", result.Rejected.Take(3).Select(r => r.Error.Code.Value)));
        }
    }

    private static async Task<long> WaitAppliedAsync(ContractNode node)
    {
        var last = await node.Get<IEventLogReader>().GetLastSequenceAsync(Ct);
        await Eventually.UntilAsync(() => node.Get<IStateReader>().CurrentSequence >= last, TestTimeouts.Container, "STA applied every record", ct: Ct);
        return last;
    }

    /// <summary>The highest sequence a persisted STA snapshot checkpoint covers (over all partitions).</summary>
    private static async Task<long> MaxCheckpointAsync(ContractNode node) =>
        await node.ScalarAsync<long?>("SELECT max(sequence) FROM wp_state.checkpoints WHERE consumer = 'state'", Ct) ?? 0;

    /// <summary>Every entity's state as §7.1 JSON (members sorted), without the time derived when it is computed.</summary>
    private static List<string> Normalised(ContractNode node, TestSite site)
    {
        var states = node.Get<IStateReader>();
        return [.. new[] { site.Server.Id.Value }.Concat(site.Doors.Concat(site.Analogs).Select(d => d.Id.Value))
            .Select(id => Canonical(JsonNode.Parse(DeviceStateJson.ToJson(states.Get(id).Value with { UpdatedAt = default })))!.ToJsonString())];
    }

    private static JsonNode? Canonical(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => KeyValuePair.Create(kv.Key, Canonical(kv.Value)))),
        JsonArray a => new JsonArray([.. a.Select(Canonical)]),
        _ => node?.DeepClone(),
    };

    /// <summary>The server scope's counters equal a recount of the states of the server and its devices.</summary>
    private static async Task ConsistentAggregatesAsync(ContractNode node, TestSite site)
    {
        var states = node.Get<IStateReader>();
        var expected = states.GetMany([site.Server.Id.Value, .. site.Doors.Select(d => d.Id.Value)])
            .GroupBy(s => s.Summary.State).ToDictionary(g => g.Key, g => g.Count());
        await Eventually.UntilAsync(() =>
        {
            var counts = node.Get<IAggregateReader>().Get(new AggregateScope(AggregateScopeKind.Server, site.Server.Id.Value));
            return counts.Total == site.Doors.Count + 1 && expected.All(e => counts.ByState.GetValueOrDefault(e.Key) == e.Value);
        }, TestTimeouts.Container, "the server's aggregates match its devices' states", ct: Ct);
    }
}
