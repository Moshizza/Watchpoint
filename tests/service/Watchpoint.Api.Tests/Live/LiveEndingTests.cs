using System.Text.Json;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Testing.Logging;
using Xunit;

namespace Watchpoint.Api.Tests.Live;

/// <summary>A connection that ends while a hub method runs is no error (spec API §8.5; T1.20d).</summary>
[Trait("layer", "U")]
[Trait("spec", "API")]
public sealed class LiveEndingTests : IDisposable
{
    private readonly LogCollector _logs = new();
    private readonly ILoggerFactory _loggers;

    public LiveEndingTests() => _loggers = LoggerFactory.Create(b => b.AddProvider(_logs));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _loggers.Dispose();
        _logs.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task API_U_091_A_connection_that_ends_while_a_subscription_starts_leaves_nothing_and_logs_no_error(bool closes)
    {
        var data = new SlowTopic();
        await using var live = Harness(data);
        using var aborted = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var subscribing = live.Connection.SubscribeAsync(new SubscriptionRequest("slow", null, null, "s1", null), aborted.Token);
        await data.Reading.Task.WaitAsync(Ct);
        if (closes)
        {
            // The hub removes the connection; its token is not the one of the running method.
            await live.Connection.DisposeAsync();
            data.Read.SetResult();
        }
        else
        {
            await aborted.CancelAsync();
        }

        await subscribing;

        live.Connection.SubscriptionCount.ShouldBe(0);
        data.Feed.Listeners.ShouldBe(0);
        live.ActiveSubscriptions("slow").ShouldBe(0);
        Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task API_U_092_A_connection_that_ends_while_a_subscription_is_created_leaves_nothing()
    {
        var data = new SlowTopic { HoldCreate = true };
        data.Read.SetResult();
        await using var live = Harness(data);

        var subscribing = live.Connection.SubscribeAsync(new SubscriptionRequest("slow", null, null, "s1", null), Ct);
        await data.Creating.Task.WaitAsync(Ct);
        await live.Connection.DisposeAsync();
        data.Created.SetResult();
        await subscribing;

        live.Connection.SubscriptionCount.ShouldBe(0);
        data.Feed.Listeners.ShouldBe(0);
        live.ActiveSubscriptions("slow").ShouldBe(0);
        Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task API_U_093_A_connection_that_ends_while_a_filter_is_changed_is_no_error()
    {
        var data = new SlowTopic();
        data.Read.SetResult();
        await using var live = Harness(data);
        using var aborted = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        (await live.SubscribeAsync("slow")).Error.ShouldBeNull();
        data.Hold();

        var updating = live.Connection.UpdateAsync("s1", new SubscriptionRequest("slow", "{}", null, "s1", null), aborted.Token);
        await data.Reading.Task.WaitAsync(Ct);
        await aborted.CancelAsync();
        await updating;

        await live.Connection.DisposeAsync();
        data.Feed.Listeners.ShouldBe(0);
        live.ActiveSubscriptions("slow").ShouldBe(0);
        Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task API_U_094_A_cancellation_that_is_not_the_end_of_the_connection_is_still_reported()
    {
        var data = new SlowTopic { Failure = new OperationCanceledException("the read timed out") };
        data.Read.SetResult();
        await using var live = Harness(data);

        var result = await live.SubscribeAsync("slow");

        result.Error!.Code.ShouldBe("common.unavailable");
        live.Connection.SubscriptionCount.ShouldBe(0);
        data.Feed.Listeners.ShouldBe(0);
        live.ActiveSubscriptions("slow").ShouldBe(0);
        Errors.ShouldHaveSingleItem();
    }

    private IEnumerable<CapturedLog> Errors => _logs.Entries.Where(e => e.Level >= LogLevel.Warning);

    private LiveHarness Harness(ILiveTopic topic) => new([topic], logger: _loggers.CreateLogger("live"));

    /// <summary>A topic on <see cref="LiveSubscription{T}"/> whose reads wait for the test.</summary>
    private sealed class SlowTopic : ILiveTopic
    {
        public LiveFeed<string> Feed { get; } = new("slow");

        public TaskCompletionSource Reading { get; private set; } = Signal();

        public TaskCompletionSource Read { get; private set; } = Signal();

        public TaskCompletionSource Creating { get; } = Signal();

        public TaskCompletionSource Created { get; } = Signal();

        public bool HoldCreate { get; init; }

        public Exception? Failure { get; init; }

        public string Name => "slow";

        public PermissionCode? Permission => null;

        public bool Coalescable => true;

        public int? MaxPerConnection => null;

        public IReadOnlyList<Type> ItemTypes { get; } = [];

        public void Hold()
        {
            Reading = Signal();
            Read = Signal();
        }

        public async ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct)
        {
            if (HoldCreate)
            {
                Creating.SetResult();
                await Created.Task.WaitAsync(Ct);
            }

            return Result.Success<ILiveSubscription>(new Subscription(this, sink));
        }

        private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        private sealed class Subscription(SlowTopic topic, ILiveSink sink) : LiveSubscription<string>(topic.Feed, sink)
        {
            public override ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct) => Apply(ct);

            private async ValueTask<Result> Apply(CancellationToken ct)
            {
                await RestartAsync(null, null, ct);
                return Result.Success();
            }

            protected override async ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct)
            {
                topic.Reading.TrySetResult();
                await topic.Read.Task.WaitAsync(ct);
                return topic.Failure is { } failure ? throw failure : [];
            }

            protected override ValueTask DeliverAsync(long sequence, string change, CancellationToken ct) => ValueTask.CompletedTask;
        }
    }
}
