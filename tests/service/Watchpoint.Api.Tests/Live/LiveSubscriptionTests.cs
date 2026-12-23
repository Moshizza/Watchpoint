using System.Collections.Concurrent;
using System.Text.Json;
using Shouldly;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Kernel.Results;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Live;
using Xunit;

namespace Watchpoint.Api.Tests.Live;

/// <summary>The subscription shared by the live topics (spec API §8.4; T1.25e).</summary>
[Trait("layer", "U")]
[Trait("spec", "API")]
public sealed class LiveSubscriptionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task API_U_067_A_change_that_cannot_be_delivered_gives_a_fresh_snapshot()
    {
        var data = new Data();
        await using var subscription = new Subscription(data);
        await subscription.StartAsync(Ct);

        subscription.FailDeliveries = 1;
        data.Set("a", 1);
        data.Set("b", 1);

        await subscription.SettledAsync();
        subscription.Client.View.ShouldBe(new Dictionary<string, object> { ["a"] = new Item("a", 1), ["b"] = new Item("b", 1) }, ignoreOrder: true);
        subscription.Snapshots.ShouldBe(2);
        subscription.Client.Overtaken.ShouldBe(0);
    }

    [Fact]
    public async Task API_U_067_A_snapshot_that_cannot_be_read_is_asked_again_with_the_next_change()
    {
        var data = new Data();
        await using var subscription = new Subscription(data);
        await subscription.StartAsync(Ct);

        subscription.FailDeliveries = 1;
        subscription.FailSnapshots = 1;
        data.Set("a", 1);
        await subscription.SettledAsync();
        data.Set("b", 1);

        await subscription.SettledAsync();
        subscription.Client.View.Keys.ShouldBe(["a", "b"], ignoreOrder: true);
    }

    [Fact]
    public async Task API_U_067_A_slow_subscriber_does_not_hold_the_producer_and_gets_a_fresh_snapshot()
    {
        var data = new Data();
        await using var slow = new Subscription(data);
        await using var other = new Subscription(data);
        await slow.StartAsync(Ct);
        await other.StartAsync(Ct);

        using var held = slow.Client.HoldNextDelta();
        data.Set("a", 0);
        await held.ReachedAsync();
        for (var i = 1; i <= LiveFeed<string>.Capacity + 100; i++)
        {
            data.Set("a", i);
            if (i % 1_000 == 0)
            {
                await other.SettledAsync(); // The other subscriber follows meanwhile.
            }
        }

        await other.SettledAsync();
        other.Snapshots.ShouldBe(1);
        other.Client.DeltaSizes.Count.ShouldBe(LiveFeed<string>.Capacity + 101);
        held.Release();

        await slow.SettledAsync();
        slow.Snapshots.ShouldBe(2);
        slow.Client.Shown<Item>("a")!.Value.ShouldBe(LiveFeed<string>.Capacity + 100);
        data.Set("a", -1);
        await slow.SettledAsync();
        slow.Client.Shown<Item>("a")!.Value.ShouldBe(-1);
        slow.Client.Overtaken.ShouldBe(0);
    }

    [Fact]
    public async Task API_U_067_Resyncs_during_changes_leave_the_client_with_the_last_state()
    {
        var data = new Data();
        await using var subscription = new Subscription(data);
        await subscription.StartAsync(Ct);

        var producers = Enumerable.Range(0, 4).Select(p => Task.Run(() =>
        {
            for (var i = 1; i <= 2_000; i++)
            {
                data.Set("p" + p, i);
            }
        }, Ct)).ToList();
        for (var i = 0; i < 50; i++)
        {
            await subscription.ResyncAsync("rightsChanged", Ct);
        }

        await Task.WhenAll(producers);
        await subscription.SettledAsync();
        subscription.Client.Overtaken.ShouldBe(0);
        subscription.Client.View.Values.Cast<Item>().Select(i => i.Value).ShouldBe([2_000, 2_000, 2_000, 2_000]);
    }

    [Fact]
    public async Task API_U_067_Nothing_is_sent_after_dispose()
    {
        var data = new Data();
        var subscription = new Subscription(data);
        await subscription.StartAsync(Ct);
        await subscription.DisposeAsync();

        data.Set("a", 1);
        await subscription.ResyncAsync("rightsChanged", Ct);
        await subscription.DisposeAsync();

        subscription.Client.View.ShouldBeEmpty();
        subscription.Client.DeltaSizes.ShouldBeEmpty();
        subscription.Snapshots.ShouldBe(1);
    }

    private sealed record Item(string Id, int Value);

    private sealed class Data
    {
        public ConcurrentDictionary<string, int> Values { get; } = new();

        public LiveFeed<string> Feed { get; } = new("test");

        public void Set(string id, int value)
        {
            Values[id] = value;
            Feed.Publish(id);
        }
    }

    private sealed class Subscription(Data data, LiveClientModel client) : LiveSubscription<string>(data.Feed, client)
    {
        public Subscription(Data data)
            : this(data, new LiveClientModel(i => ((Item)i).Id))
        {
        }

        public LiveClientModel Client => client;

        public int FailDeliveries { get; set; }

        public int FailSnapshots { get; set; }

        public int Snapshots { get; private set; }

        public override ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct) => ValueTask.FromResult(Result.Success());

        protected override ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct)
        {
            if (FailSnapshots-- > 0)
            {
                throw new InvalidOperationException("snapshot");
            }

            Snapshots++;
            return ValueTask.FromResult<IReadOnlyList<object>>([.. data.Values.Select(v => (object)new Item(v.Key, v.Value))]);
        }

        protected override ValueTask DeliverAsync(long sequence, string change, CancellationToken ct)
        {
            if (FailDeliveries-- > 0)
            {
                throw new InvalidOperationException("deliver");
            }

            Sink.Delta(sequence, new Item(change, data.Values[change]), change);
            return ValueTask.CompletedTask;
        }
    }
}
