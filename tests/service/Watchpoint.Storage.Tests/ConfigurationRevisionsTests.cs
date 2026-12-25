using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Storage.Contracts;
using Watchpoint.Storage.Internal;
using Watchpoint.Testing.Logging;
using Xunit;
using static Watchpoint.Storage.Tests.StorageTestHost;

namespace Watchpoint.Storage.Tests;

[Trait("layer", "U")]
[Trait("spec", "STO")]
public sealed class ConfigurationRevisionsTests : IDisposable
{
    private readonly FakeStorageProvider _provider = new();
    private readonly FakeTimeProvider _time = new();
    private readonly LogCollector _logs = new();
    private readonly Part _alarms = new(ConfigurationParts.Alarms);
    private readonly Part _calendars = new(ConfigurationParts.Scheduling);
    private readonly SelfRevisioned _registry = new();
    private readonly List<ConfigurationRevisions> _created = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FakeRevisionStore Store => _provider.Revisions;

    public void Dispose()
    {
        _created.ForEach(r => r.Dispose());
        _logs.Dispose();
    }

    [Fact]
    public async Task STO_U_027_Only_the_part_that_another_node_wrote_is_read_again()
    {
        var revisions = Node();
        await ReadAsync(revisions);
        (_alarms.Reads, _calendars.Reads).ShouldBe((1, 1), "what was written during the start-up may have been missed");
        await ReadAsync(revisions);
        (_alarms.Reads, _calendars.Reads).ShouldBe((1, 1));

        Store.Raise(ConfigurationParts.Alarms);
        await ReadAsync(revisions);

        (_alarms.Reads, _calendars.Reads).ShouldBe((2, 1));
    }

    [Fact]
    public async Task STO_U_028_A_part_that_fails_is_tried_again_and_holds_up_no_other()
    {
        var revisions = Node();
        await ReadAsync(revisions);
        Store.Raise(ConfigurationParts.Alarms);
        Store.Raise(ConfigurationParts.Scheduling);
        _alarms.Fails = true;

        await ReadAsync(revisions);
        await ReadAsync(revisions);

        (_alarms.Reads, _calendars.Reads).ShouldBe((3, 2), "the one again and again, the other once");
        _logs.WithEventId(1222).ShouldHaveSingleItem("once per outage").Properties["Part"].ShouldBe(ConfigurationParts.Alarms);
        revisions.Behind.ShouldBeEmpty("not for 60 s yet");

        _time.Advance(ConfigurationRevisions.BehindAfter + TimeSpan.FromSeconds(1));
        await ReadAsync(revisions);
        revisions.Behind.ShouldBe([ConfigurationParts.Alarms]);
        _logs.WithEventId(1223).ShouldNotBeEmpty();

        _alarms.Fails = false;
        await ReadAsync(revisions);
        revisions.Behind.ShouldBeEmpty();
        await ReadAsync(revisions);
        _alarms.Reads.ShouldBe(5, "reached: not read again");
        _logs.WithEventId(1224).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task STO_U_029_A_part_that_hangs_is_not_read_twice_at_once_and_holds_up_no_other()
    {
        var revisions = Node();
        await ReadAsync(revisions);
        var hangs = _alarms.Hang();
        Store.Raise(ConfigurationParts.Alarms);
        var waiting = await revisions.ReadOnceAsync(Ct);
        Store.Raise(ConfigurationParts.Scheduling);

        await ReadAsync(revisions);
        waiting.IsCompleted.ShouldBeFalse();
        (_alarms.Reads, _calendars.Reads).ShouldBe((2, 2));

        hangs.SetResult();
        await waiting;
        await ReadAsync(revisions);
        _alarms.Reads.ShouldBe(2);
    }

    [Fact]
    public async Task STO_U_030_Without_the_database_every_part_is_behind_after_a_minute()
    {
        var revisions = Node();
        await ReadAsync(revisions);
        Store.Down = true;
        await ReadAsync(revisions);
        await ReadAsync(revisions);
        _logs.WithEventId(1221).Count().ShouldBe(1);
        _time.Advance(ConfigurationRevisions.BehindAfter + TimeSpan.FromSeconds(1));
        await ReadAsync(revisions);
        revisions.Behind.ShouldBe([ConfigurationParts.Alarms, ConfigurationParts.Scheduling]);

        Store.Down = false;
        await ReadAsync(revisions);
        revisions.Behind.ShouldBeEmpty();
    }

    [Fact]
    public async Task STO_U_031_A_node_on_its_own_reads_nothing_and_refuses_nothing()
    {
        var revisions = Node(clustered: false);
        Store.Down = true;
        _time.Advance(TimeSpan.FromHours(1));

        using var publish = await revisions.CatchUpAsync([ConfigurationParts.Alarms], Ct);

        (await publish.AreCurrentAsync(null!, null!, Ct)).ShouldBeTrue();
        (await publish.HaveMovedAsync(Ct)).ShouldBeFalse();
        revisions.Behind.ShouldBeEmpty();
        (_alarms.Reads, Store.Reads).ShouldBe((0, 0));
    }

    [Fact]
    public async Task STO_U_032_A_publish_brings_its_node_up_to_date_and_sees_who_else_writes()
    {
        var revisions = Node();
        await ReadAsync(revisions);
        Store.Raise(ConfigurationParts.Alarms);
        Store.Raise(ConfigurationParts.Scheduling);

        using (var publish = await revisions.CatchUpAsync([ConfigurationParts.Alarms, "Registry"], Ct))
        {
            (_alarms.Reads, _calendars.Reads).ShouldBe((2, 2), "the checks read calendars too");
            (await publish.AreCurrentAsync(null!, null!, Ct)).ShouldBeTrue();
            (await publish.HaveMovedAsync(Ct)).ShouldBeFalse();

            Store.Raise(ConfigurationParts.Scheduling);
            (await publish.AreCurrentAsync(null!, null!, Ct)).ShouldBeTrue("not a part it touches");
            Store.Raise(ConfigurationParts.Alarms);
            (await publish.AreCurrentAsync(null!, null!, Ct)).ShouldBeFalse();
            (await publish.HaveMovedAsync(Ct)).ShouldBeTrue();
            await ReadAsync(revisions);
            _alarms.Reads.ShouldBe(2, "the publish holds the part");
        }

        // Again, and this time only the publish itself writes.
        using (var publish = await revisions.CatchUpAsync([ConfigurationParts.Alarms], Ct))
        {
            Store.Raise(ConfigurationParts.Alarms);
            Store.WrittenByPublish.Add(ConfigurationParts.Alarms);
            (await publish.AreCurrentAsync(null!, null!, Ct)).ShouldBeTrue();
            publish.InForce(ConfigurationParts.Alarms);
        }

        await ReadAsync(revisions);
        _alarms.Reads.ShouldBe(3, "what this node published is in force already");
    }

    [Fact]
    public async Task STO_U_033_A_publish_needs_the_parts_it_touches_and_no_others()
    {
        var revisions = Node();
        await ReadAsync(revisions);
        Store.Raise(ConfigurationParts.Alarms);
        _alarms.Fails = true;

        (await revisions.CatchUpAsync([ConfigurationParts.Scheduling], Ct)).Dispose();
        var refused = await Should.ThrowAsync<ConfigurationNotCurrentException>(() => revisions.CatchUpAsync([ConfigurationParts.Alarms], Ct));
        refused.Part.ShouldBe(ConfigurationParts.Alarms);

        // The refused publish holds nothing any more.
        _alarms.Fails = false;
        (await revisions.CatchUpAsync([ConfigurationParts.Alarms], Ct)).Dispose();
    }

    [Fact]
    public async Task STO_U_039_A_part_with_a_revision_of_its_own_is_asked_the_same()
    {
        var revisions = Node();
        await ReadAsync(revisions);
        _registry.Behind = true;
        revisions.Behind.ShouldBe(["Registry"]);
        _registry.Behind = false;

        // Touched: brought up to date first; what others wrote before the publish got hold of it counts.
        _registry.Stored = 5;
        using (var publish = await revisions.CatchUpAsync(["Registry"], Ct))
        {
            _registry.Revision.ShouldBe(5);
            (await publish.AreCurrentAsync(null!, null!, Ct)).ShouldBeTrue();
            (await publish.HaveMovedAsync(Ct)).ShouldBeFalse();
            _registry.Revision = 6;
            (await publish.AreCurrentAsync(null!, null!, Ct)).ShouldBeFalse();
        }

        // Not touched: a device added meanwhile changes nothing, but it may be why a module refused.
        _registry.Stored = 6;
        using (var publish = await revisions.CatchUpAsync([ConfigurationParts.Alarms], Ct))
        {
            _registry.Stored = 7;
            (await publish.HaveMovedAsync(Ct)).ShouldBeTrue();
            (await publish.AreCurrentAsync(null!, null!, Ct)).ShouldBeTrue();
        }

        // Unreadable: only a publish that touches it needs it.
        _registry.Fails = true;
        (await revisions.CatchUpAsync([ConfigurationParts.Alarms], Ct)).Dispose();
        (await Should.ThrowAsync<ConfigurationNotCurrentException>(() => revisions.CatchUpAsync(["Registry"], Ct))).Part.ShouldBe("Registry");
    }

    private sealed class SelfRevisioned : ISelfRevisionedPart
    {
        public string Part => "Registry";

        public long Revision { get; set; }

        public long Stored { get; set; }

        public bool Behind { get; set; }

        public bool Fails { get; set; }

        bool ISelfRevisionedPart.IsBehind => Behind;

        public Task CatchUpAsync(CancellationToken ct)
        {
            if (Fails)
            {
                return Task.FromException(new InvalidOperationException("not readable"));
            }

            Revision = Stored;
            return Task.CompletedTask;
        }
    }

    /// <summary>Compares once. The parts of these tests are read at once, except the one that hangs: nobody waits for that one.</summary>
    private static async Task ReadAsync(ConfigurationRevisions revisions) => _ = await revisions.ReadOnceAsync(Ct);

    /// <summary>The revisions of a node with some parts, started.</summary>
    internal static ConfigurationRevisions Node(IStoreConnectionFactory connections, FakeTimeProvider time, LogCollector logs, bool clustered,
        ISelfRevisionedPart? registry, params IConfigurationPart[] parts)
    {
        var services = new ServiceCollection();
        services.AddSingleton(connections);
        foreach (var part in parts)
        {
            services.AddSingleton(part);
        }

        if (registry is not null)
        {
            services.AddSingleton(registry);
        }

        if (clustered)
        {
            services.AddSingleton<IWorkOwnership>(new Clustered());
        }

        var revisions = new ConfigurationRevisions(services.BuildServiceProvider(), time, Logger<ConfigurationRevisions>(logs));
        revisions.Start();
        return revisions;
    }

    private ConfigurationRevisions Node(bool clustered = true)
    {
        var revisions = Node(new StoreConnectionFactory(Holder(Settings(), true, _provider)), _time, _logs, clustered, _registry, _calendars, _alarms);
        _created.Add(revisions);
        return revisions;
    }

    private sealed class Part(string name) : IConfigurationPart
    {
        private TaskCompletionSource? _hang;

        public bool Fails { get; set; }

        public int Reads { get; private set; }

        string IConfigurationPart.Part => name;

        public TaskCompletionSource Hang() => _hang = new TaskCompletionSource();

        public async Task ReloadAsync(CancellationToken ct)
        {
            Reads++;
            if (Fails)
            {
                throw new InvalidOperationException("not readable");
            }

            if (_hang is { } hang)
            {
                _hang = null;
                await hang.Task;
            }
        }
    }

    private sealed class Clustered : IWorkOwnership
    {
        public event Action<WorkOwnershipChange>? Changed
        {
            add { }
            remove { }
        }

        public bool IsClustered => true;

        public bool OwnsPartition(int partition) => true;

        public ulong? PartitionFence(int partition) => null;

        public bool OwnsConnection(ConnectionId connection) => true;

        public ulong? ConnectionFence(ConnectionId connection) => null;

        public void DeclareConnections(IReadOnlyCollection<ConnectionId> connections)
        {
        }

        public void ReportFencedOut(int partition)
        {
        }
    }
}
