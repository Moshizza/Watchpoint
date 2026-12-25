using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Kernel.Ids;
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

    [Theory]
    [InlineData("rightsChanged", 0)]
    [InlineData("overflow", 1)]
    public async Task API_U_099_After_a_change_of_rights_nothing_stays_while_the_data_cannot_be_read(string reason, int stays)
    {
        var data = new Data();
        data.Values["a"] = 1;
        await using var subscription = new Subscription(data);
        await subscription.StartAsync(Ct);

        subscription.FailSnapshots = 1;
        await Should.ThrowAsync<InvalidOperationException>(async () => await subscription.ResyncAsync(reason, Ct));

        // A right that went takes the content with it; for any other reason the client keeps it until the new one is there.
        subscription.Client.View.Count.ShouldBe(stays);
    }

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
    public async Task API_U_067_A_read_that_times_out_does_not_end_the_subscription()
    {
        var data = new Data();
        await using var subscription = new Subscription(data) { Failure = () => new TaskCanceledException("timeout") };
        await subscription.StartAsync(Ct);

        subscription.FailDeliveries = 1;
        subscription.FailSnapshots = 1;
        data.Set("a", 1);
        await subscription.SettledAsync();
        data.Set("b", 1);

        await subscription.SettledAsync();
        subscription.Client.View.Keys.ShouldBe(["a", "b"], ignoreOrder: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task API_U_067_A_snapshot_that_fails_is_asked_again_with_a_back_off_and_no_change(bool resync)
    {
        var time = new CountingTime();
        var data = new Data(time);
        await using var subscription = new Subscription(data);
        await subscription.StartAsync(Ct);

        subscription.FailSnapshots = 8;
        if (resync)
        {
            data.Values["a"] = 1;
            await Should.ThrowAsync<InvalidOperationException>(async () => await subscription.ResyncAsync("rightsChanged", Ct));
        }
        else
        {
            subscription.FailDeliveries = 1;
            data.Set("a", 1);
            await subscription.SettledAsync();
        }

        // One attempt failed already; the next ones come after 1, 2, 4, 8, 16, 32, 60 s and the last one works after 60 s more.
        var attempts = subscription.Attempts;
        var timers = 0;
        foreach (var seconds in new[] { 1, 2, 4, 8, 16, 32, 60, 60 })
        {
            await Eventually.UntilAsync(() => time.Created == timers + 1, ct: Ct);
            timers++;
            time.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromMilliseconds(1));
            subscription.Attempts.ShouldBe(attempts);
            time.Advance(TimeSpan.FromMilliseconds(1));
            attempts++;
            await Eventually.UntilAsync(() => subscription.Attempts == attempts, ct: Ct);
        }

        await Eventually.UntilAsync(() => subscription.Client.View.Count == 1, ct: Ct);
        time.Advance(TimeSpan.FromMinutes(10));
        subscription.Attempts.ShouldBe(attempts);
        data.Set("b", 1);
        await subscription.SettledAsync();
        subscription.Client.View.Keys.ShouldBe(["a", "b"], ignoreOrder: true);
    }

    [Fact]
    public async Task API_U_067_Closing_ends_the_back_off()
    {
        var time = new CountingTime();
        var data = new Data(time);
        var subscription = new Subscription(data);
        await subscription.StartAsync(Ct);
        subscription.FailDeliveries = 1;
        subscription.FailSnapshots = 100;
        data.Set("a", 1);
        await subscription.SettledAsync();
        var attempts = subscription.Attempts;

        await subscription.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct);

        time.Advance(TimeSpan.FromMinutes(10));
        subscription.Attempts.ShouldBe(attempts);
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

    [Fact]
    public async Task API_U_067_Closing_ends_a_delivery_that_is_under_way()
    {
        var data = new Data();
        var subscription = new Subscription(data) { Blocked = true };
        await subscription.StartAsync(Ct);
        data.Set("a", 1);
        await subscription.Delivering.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        // Dispose waits for the task of the subscription, so nothing of it is left once it returns.
        await subscription.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct);

        data.Feed.Listeners.ShouldBe(0);
    }

    [Fact]
    public async Task API_U_067_Closing_the_connection_ends_its_subscriptions()
    {
        var data = new Data();
        var h = new LiveHarness([new Topic(data)]);
        (await h.SubscribeAsync("test", id: "s2")).Error.ShouldBeNull();
        (await h.SubscribeAsync("test")).Error.ShouldBeNull();
        data.Feed.Listeners.ShouldBe(2);
        data.Set("a", 1);

        await h.DisposeAsync();

        data.Feed.Listeners.ShouldBe(0);
    }

    private sealed class Topic(Data data) : ILiveTopic
    {
        public string Name => "test";

        public PermissionCode? Permission => null;

        public bool Coalescable => true;

        public int? MaxPerConnection => null;

        public IReadOnlyList<Type> ItemTypes => [];

        public ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success<ILiveSubscription>(new Quiet(data, sink)));

        private sealed class Quiet(Data data, ILiveSink sink) : LiveSubscription<string>(data.Feed, sink)
        {
            public override ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct) => ValueTask.FromResult(Result.Success());

            protected override ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<object>>([]);

            protected override ValueTask DeliverAsync(long sequence, string change, CancellationToken ct) => ValueTask.CompletedTask;
        }
    }

    /// <summary>A fake clock that tells when a wait began.</summary>
    private sealed class CountingTime : FakeTimeProvider
    {
        private int _created;

        public int Created => Volatile.Read(ref _created);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref _created);
            return timer;
        }
    }

    private sealed record Item(string Id, int Value);

    private sealed class Data(TimeProvider? time = null)
    {
        public ConcurrentDictionary<string, int> Values { get; } = new();

        public LiveFeed<string> Feed { get; } = new("test", time: time);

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

        private readonly TaskCompletionSource _delivering = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Blocked { get; init; }

        public Task Delivering => _delivering.Task;

        private int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);

        public Func<Exception> Failure { get; init; } = () => new InvalidOperationException("test");

        public int FailDeliveries { get; set; }

        public int FailSnapshots { get; set; }

        public int Snapshots { get; private set; }

        public override ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct) => ValueTask.FromResult(Result.Success());

        protected override ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _attempts);
            if (FailSnapshots-- > 0)
            {
                throw Failure();
            }

            Snapshots++;
            return ValueTask.FromResult<IReadOnlyList<object>>([.. data.Values.Select(v => (object)new Item(v.Key, v.Value))]);
        }

        protected override async ValueTask DeliverAsync(long sequence, string change, CancellationToken ct)
        {
            _delivering.TrySetResult();
            if (Blocked)
            {
                await new TaskCompletionSource().Task.WaitAsync(ct); // Until the subscription is closed.
            }

            if (FailDeliveries-- > 0)
            {
                throw Failure();
            }

            Sink.Delta(sequence, new Item(change, data.Values[change]), change);
        }
    }
}
