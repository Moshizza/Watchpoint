using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Internal;
using Watchpoint.State.Tests.Support;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.State.Tests;

/// <summary>What the owner of a partition tells the other nodes beside the log (spec STA §8.5).</summary>
public sealed class SharingTests : IAsyncDisposable
{
    private static readonly TimeSpan _staleAfter = TimeSpan.FromMinutes(10);
    private readonly Network _network = new();
    private readonly List<Node> _nodes = [];
    private readonly Device _device = TestEntities.Door();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private int Partition => Partitioning.Of(_device.Id.Value);

    public async ValueTask DisposeAsync()
    {
        foreach (var node in _nodes)
        {
            await node.Sharing.StopAsync(CancellationToken.None);
            node.Sharing.Dispose();
        }
    }

    [Fact]
    public async Task STA_U_089_Every_node_shows_what_is_stale_and_when_things_were_last_seen()
    {
        var (a, b) = await StartAsync();
        Report("closed", a, b);
        await TickAsync(a);

        // Seen again without a change: only the owner hears of it, and tells it within the interval, without a notice.
        using var changes = b.State.Fanout.Subscribe("test", 100);
        a.State.Time.Advance(TimeSpan.FromMinutes(5));
        var seen = Touch(a);
        await TickAsync(a);
        Shown(b).ShouldBe((Quality.Good, seen));
        changes.Changes.TryRead(out _).ShouldBeFalse();

        a.State.Time.Advance(_staleAfter + TimeSpan.FromSeconds(1));
        await TickAsync(a);
        Shown(b).ShouldBe((Quality.Stale, seen));
        changes.Changes.TryRead(out var change).ShouldBeTrue();
        change!.ChangedProperties.ShouldBe([TestTypes.Position]);

        // Told at the next tick, not only with the next complete message.
        a.State.Time.Advance(TimeSpan.FromSeconds(1));
        seen = Touch(a);
        await TickAsync(a);
        Shown(b).ShouldBe((Quality.Good, seen));
        changes.Changes.TryRead(out _).ShouldBeTrue();
    }

    [Fact]
    public async Task STA_U_090_A_lost_message_is_made_good_by_the_next_complete_one()
    {
        var (a, b) = await StartAsync();
        Report("closed", a, b);
        await TickAsync(a);
        a.State.Time.Advance(_staleAfter + TimeSpan.FromSeconds(1));
        await TickAsync(a, lost: true);
        Shown(b).Quality.ShouldBe(Quality.Good);
        a.State.Time.Advance(StateSharing.Interval);
        await TickAsync(a);
        Shown(b).Quality.ShouldBe(Quality.Stale);

        Touch(a);
        await TickAsync(a, lost: true);
        Shown(b).Quality.ShouldBe(Quality.Stale);
        a.State.Time.Advance(StateSharing.Interval);
        await TickAsync(a);
        Shown(b).Quality.ShouldBe(Quality.Good);
    }

    [Fact]
    public async Task STA_U_091_A_message_about_another_value_or_from_an_earlier_owner_changes_nothing()
    {
        var (a, b) = await StartAsync();
        Report("closed", a, b);
        await TickAsync(a);

        // B has a newer value than the one A marks as stale.
        a.State.Time.Advance(_staleAfter + TimeSpan.FromSeconds(1));
        var newer = a.State.Records.Property(_device.Id, null, TestTypes.Position, WpValue.Enum("open"));
        b.State.Apply(newer);
        await TickAsync(a);
        Shown(b).ShouldBe((Quality.Good, newer.Envelope.Ts));

        // C has the partition now; what A still sends is from before.
        a.State.Apply(newer);
        var c = await AddNodeAsync();
        c.State.Apply(newer);
        c.Own(Partition, 2);
        await TickAsync(c);
        a.State.Time.Advance(_staleAfter - TimeSpan.FromSeconds(5));
        var seen = Touch(c);
        await TickAsync(c);
        a.State.Time.Advance(TimeSpan.FromSeconds(10));
        await TickAsync(a);
        Shown(a).Quality.ShouldBe(Quality.Stale);
        Shown(b).ShouldBe((Quality.Good, seen));
        a.State.Time.Advance(_staleAfter);
        await TickAsync(c);
        Shown(b).Quality.ShouldBe(Quality.Stale);

        // And an owner takes nothing from others.
        Touch(a);
        await TickAsync(a);
        Shown(c).Quality.ShouldBe(Quality.Stale);
        c.State.Store.ApplyShared(Partition, new SharedState(9, [.. a.State.Store.GetShared(Partition)]), a.State.Time.GetUtcNow());
        Shown(c).Quality.ShouldBe(Quality.Stale, "a message that waited while C took over");
    }

    [Fact]
    public async Task STA_U_092_A_node_that_takes_over_knows_when_the_values_were_last_seen()
    {
        var (a, b) = await StartAsync();
        Report("closed", a, b);
        a.State.Time.Advance(TimeSpan.FromMinutes(8));
        var seen = Touch(a);
        await TickAsync(a);

        a.State.Time.Advance(TimeSpan.FromMinutes(4));
        a.Ownership.Lose(Partition);
        b.Own(Partition, 2);
        await TickAsync(b);
        Shown(b).ShouldBe((Quality.Good, seen));
        a.State.Time.Advance(TimeSpan.FromMinutes(7));
        await TickAsync(b);
        Shown(b).Quality.ShouldBe(Quality.Stale);
    }

    [Fact]
    public async Task STA_U_093_The_last_contact_of_a_server_reaches_every_node()
    {
        var (a, b) = await StartAsync();
        var server = TestEntities.Server();
        a.State.Registry.CreateServer(server);
        var partition = Partitioning.Of(server.Id.Value);
        a.Own(partition, 1);
        b.State.Subscriber.OnFollowing([partition]);
        var online = a.State.Records.Health(null, server.Id, Connectivity.Online);
        a.State.Apply(online);
        b.State.Apply(online);
        a.State.Time.Advance(TimeSpan.FromMinutes(1));
        var seen = a.State.Time.GetUtcNow();
        a.State.Touch(new TouchInfo(null, server.Id, null, seen, seen), partition);

        await TickAsync(a, partition: partition);

        b.State.Store.Get(server.Id.Value).Value.Health.LastContact.ShouldBe(seen);
    }

    [Fact]
    public async Task STA_U_096_A_lower_lease_counts_again_when_the_higher_one_is_silent()
    {
        // The store of the leases was restored: the tokens start lower than before.
        var (a, b) = await StartAsync();
        Report("closed", a, b);
        a.Own(Partition, 90);
        await TickAsync(a);
        a.Ownership.Lose(Partition);
        a.Own(Partition, 2);

        a.State.Time.Advance(3 * StateSharing.Interval - TimeSpan.FromSeconds(1));
        var seen = Touch(a);
        await TickAsync(a);
        Shown(b).LastSeen.ShouldNotBe(seen, "the owner with the higher one may be there still");

        a.State.Time.Advance(StateSharing.Interval);
        await TickAsync(a);
        Shown(b).LastSeen.ShouldBe(seen);
    }

    [Fact]
    public void STA_U_094_A_large_partition_is_told_in_several_messages()
    {
        var seen = TestTime.CreateProvider().GetUtcNow();
        var entities = Enumerable.Range(0, 4_000).Select(_ => Guid.NewGuid()).Order()
            .Select(id => new SharedEntity(id, seen, [.. Enumerable.Range(0, 20).Select(i => new SharedProperty(PropertyPath.FromTrusted("sensor.value" + i), 1_000_000 + i, seen, i % 2 == 0))])).ToList();

        var messages = SharedState.Write(7, entities, IPartitionBroadcast.MaxMessageBytes * 3 / 4).ToList();

        messages.Count.ShouldBeGreaterThan(1);
        messages.ShouldAllBe(m => m.Length <= IPartitionBroadcast.MaxMessageBytes);
        var read = messages.Select(m => SharedState.Read(m)!).ToList();
        read.ShouldAllBe(m => m.Fence == 7);
        read.SelectMany(m => m.Entities).Select(e => (e.Id, e.LastContact)).ShouldBe(entities.Select(e => (e.Id, e.LastContact)));
        read.SelectMany(m => m.Entities).SelectMany(e => e.Properties).ShouldBe(entities.SelectMany(e => e.Properties));

        // Another version of the software.
        messages[0][0]++;
        SharedState.Read(messages[0]).ShouldBeNull();
    }

    [Fact]
    public async Task STA_U_095_A_single_node_tells_nothing()
    {
        var state = new StateFixture();
        using var sharing = new StateSharing(state.Store, state.Work, new SingleNodeWorkOwnership(), _network, state.Time, NullLogger<StateSharing>.Instance);
        await sharing.StartAsync(Ct);
        sharing.OnTick(3, state.Time.GetUtcNow());
        await sharing.ExecuteTask!;
        _network.Sent.ShouldBeEmpty();
        _network.Listeners.ShouldBe(0);
        state.Store.PartitionStore(3).StaleChanges.ShouldBeNull();
    }

    private static (Quality Quality, DateTimeOffset? LastSeen) Shown(Node node, Device device)
    {
        var property = node.State.Store.Get(device.Id.Value).Value.Properties[TestTypes.Position];
        return (property.Quality, property.LastSeen);
    }

    private (Quality Quality, DateTimeOffset? LastSeen) Shown(Node node) => Shown(node, _device);

    private void Report(string position, params Node[] nodes)
    {
        var record = nodes[0].State.Records.Property(_device.Id, null, TestTypes.Position, WpValue.Enum(position));
        foreach (var node in nodes)
        {
            node.State.Apply(record);
        }
    }

    private DateTimeOffset Touch(Node node)
    {
        var now = node.State.Time.GetUtcNow();
        node.State.Touch(new TouchInfo(_device.Id, null, TestTypes.Position, now, now), Partition);
        return now;
    }

    /// <summary>One tick of the owner, until its messages arrived.</summary>
    private async Task TickAsync(Node node, bool lost = false, int? partition = null)
    {
        _network.Loses = lost;
        var before = _network.Handled;
        var p = partition ?? Partition;
        node.State.Tick(p);
        node.Sharing.OnTick(p, node.State.Time.GetUtcNow());
        await Eventually.UntilAsync(() => _network.Handled > before, ct: Ct);
    }

    /// <summary>A owns the partition of the device and B follows it.</summary>
    private async Task<(Node A, Node B)> StartAsync()
    {
        var a = await AddNodeAsync();
        a.State.Registry.CreateDevice(_device);
        var b = await AddNodeAsync();
        a.Own(Partition, 1);
        b.State.Subscriber.OnFollowing([Partition]);
        return (a, b);
    }

    private async Task<Node> AddNodeAsync()
    {
        var state = new StateFixture(previous: _nodes.FirstOrDefault()?.State);
        if (_nodes.Count == 0)
        {
            state.Types.Add(TestTypes.Door(_staleAfter));
        }

        var ownership = new TestWorkOwnership();
        var node = new Node(state, ownership, new StateSharing(state.Store, state.Work, ownership, _network, state.Time, NullLogger<StateSharing>.Instance));
        _nodes.Add(node);
        await state.RecoverAsync();
        await node.Sharing.StartAsync(Ct);
        await Eventually.UntilAsync(() => _network.Listeners == _nodes.Count, ct: Ct);
        return node;
    }

    private sealed record Node(StateFixture State, TestWorkOwnership Ownership, StateSharing Sharing)
    {
        public void Own(int partition, ulong fence)
        {
            Ownership.Gain(partition, fence);
            State.Gain([partition]);
        }
    }

    /// <summary>The messages between the nodes, in order.</summary>
    private sealed class Network : IPartitionBroadcast
    {
        private readonly ConcurrentDictionary<object, Action<int, ReadOnlyMemory<byte>>> _handlers = new();
        private int _handled;

        public ConcurrentQueue<byte[]> Sent { get; } = new();

        public bool Loses { get; set; }

        public int Listeners => _handlers.Count;

        public int Handled => Volatile.Read(ref _handled);

        public Task PublishAsync(string topic, int partition, ReadOnlyMemory<byte> message, CancellationToken ct)
        {
            Sent.Enqueue(message.ToArray());
            foreach (var handler in Loses ? [] : _handlers.Values)
            {
                handler(partition, message);
            }

            Interlocked.Increment(ref _handled);
            return Task.CompletedTask;
        }

        public Task<IAsyncDisposable> SubscribeAsync(string topic, Action<int, ReadOnlyMemory<byte>> handler, CancellationToken ct)
        {
            var key = new object();
            _handlers[key] = handler;
            return Task.FromResult<IAsyncDisposable>(new Subscription(() => _handlers.TryRemove(key, out _)));
        }

        private sealed class Subscription(Action end) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                end();
                return ValueTask.CompletedTask;
            }
        }
    }
}
