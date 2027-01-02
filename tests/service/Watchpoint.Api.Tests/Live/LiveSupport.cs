using System.Text.Json;
using MessagePack;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Api.Internal.Auth;
using Watchpoint.Api.Internal.Live;
using Watchpoint.Api.Tests.Support;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Testing.Async;
using Xunit;
using CurrentUser = Watchpoint.Api.Internal.Auth.CurrentUser;

namespace Watchpoint.Api.Tests.Live;

/// <summary>A delta item that merges: the union of changed values, the latest wins.</summary>
[MessagePackObject]
public sealed record TestDelta([property: Key(0)] string Id, [property: Key(1)] Dictionary<string, int> Changed) : ILiveDeltaItem
{
    public object Merge(object later)
    {
        var next = (TestDelta)later;
        var merged = new Dictionary<string, int>(Changed);
        foreach (var (k, v) in next.Changed)
        {
            merged[k] = v;
        }

        return new TestDelta(Id, merged);
    }
}

/// <summary>Several delta items under one sequence.</summary>
internal sealed record TestBatch(IReadOnlyList<object> Items) : ILiveDeltaBatch;

/// <summary>A client that records what the server sends.</summary>
internal sealed class RecordingClient : ILiveHubClient
{
    private readonly List<object> _messages = [];

    /// <summary>Gets or sets a client that does not read: every send waits for this task, as SignalR's do once the buffers are full.</summary>
    public Task? Reads { get; set; }

    public IReadOnlyList<object> Messages
    {
        get
        {
            lock (_messages)
            {
                return [.. _messages];
            }
        }
    }

    public IEnumerable<T> Of<T>() => Messages.OfType<T>();

    public Task Snapshot(SnapshotMessage message) => Add(message);

    public Task Delta(DeltaMessage message) => Add(message);

    public Task Resync(ResyncMessage message) => Add(message);

    public Task Notice(NoticeMessage message) => Add(message);

    public Task Closing(ClosingMessage message) => Add(message);

    public Task WaitForAsync(Func<IReadOnlyList<object>, bool> condition, string because) =>
        Eventually.UntilAsync(() => condition(Messages), because: because, ct: TestContext.Current.CancellationToken);

    public TestDelta[] Deltas(string subscription) =>
        [.. Of<DeltaMessage>().Where(d => d.SubscriptionId == subscription).SelectMany(d => LiveSerializer.Deserialize<TestDelta>(d.ItemsMsgPack))];

    private Task Add(object message)
    {
        if (Reads is { IsCompleted: false } reads)
        {
            return reads;
        }

        lock (_messages)
        {
            _messages.Add(message);
        }

        return Task.CompletedTask;
    }
}

/// <summary>A scriptable topic; its subscriptions keep the sink so tests can push messages.</summary>
internal sealed class ScriptTopic(string name, bool coalescable, PermissionCode? permission = null, int? maxPerConnection = null, bool operationRead = false) : ILiveTopic
{
    public List<ScriptSubscription> Subscriptions { get; } = [];

    /// <summary>Gets what a subscription that resumes may have missed, in order.</summary>
    public List<(long Sequence, string Key, int Value)> Changes { get; } = [];

    public string Name => name;

    public PermissionCode? Permission => permission;

    public bool OperationRead => operationRead;

    public bool Coalescable => coalescable;

    public int? MaxPerConnection => maxPerConnection;

    public IReadOnlyList<Type> ItemTypes => [typeof(TestDelta)];

    public Func<JsonElement, Error?> Validate { get; set; } = _ => null;

    public ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct)
    {
        if (Validate(filter) is { } error)
        {
            return ValueTask.FromResult<Result<ILiveSubscription>>(error);
        }

        var subscription = new ScriptSubscription(sink, filter, resumeFrom, Changes);
        lock (Subscriptions)
        {
            Subscriptions.Add(subscription);
        }

        return ValueTask.FromResult(Result.Success<ILiveSubscription>(subscription));
    }
}

internal sealed class ScriptSubscription(ILiveSink sink, JsonElement filter, long? resumeFrom, IReadOnlyList<(long Sequence, string Key, int Value)>? changes = null) : ILiveSubscription
{
    public ILiveSink Sink => sink;

    public long? ResumeFrom => resumeFrom;

    public JsonElement Filter { get; private set; } = filter;

    public List<string> Resyncs { get; } = [];

    public bool Disposed { get; private set; }

    public ValueTask<SubscribeOutcome> StartAsync(CancellationToken ct)
    {
        if (resumeFrom is { } from)
        {
            foreach (var (sequence, key, value) in (changes ?? []).Where(c => c.Sequence > resumeFrom))
            {
                Push(sequence, key, value);
                from = sequence;
            }

            return ValueTask.FromResult(new SubscribeOutcome(true, from));
        }

        sink.SendSnapshot(1, [new TestDelta("snap", new Dictionary<string, int> { ["v"] = 0 })]);
        return ValueTask.FromResult(new SubscribeOutcome(false, 1));
    }

    /// <summary>Gets or sets what a change of the filter does; it may fail.</summary>
    public Func<Task> OnFilter { get; set; } = () => Task.CompletedTask;

    public async ValueTask<Result> UpdateFilterAsync(JsonElement newFilter, CancellationToken ct)
    {
        Filter = newFilter;
        await OnFilter();
        return Result.Success();
    }

    /// <summary>Gets or sets how many resyncs say nothing at all, and how many fail between the resync and the snapshot.</summary>
    public int SilentResyncs { get; set; }

    public int FailingSnapshots { get; set; }

    /// <summary>Gets or sets what a resync waits for before it says anything, as a topic that reads its data; it may fail.</summary>
    public Func<Task> BeforeResync { get; set; } = () => Task.CompletedTask;

    public async ValueTask ResyncAsync(string reason, CancellationToken ct)
    {
        Resyncs.Add(reason);
        await BeforeResync().WaitAsync(ct);
        if (SilentResyncs > 0)
        {
            SilentResyncs--;
            return;
        }

        sink.Resync(reason);
        if (FailingSnapshots > 0)
        {
            FailingSnapshots--;
            throw new InvalidOperationException("The data cannot be read.");
        }

        sink.SendSnapshot(2, [new TestDelta("snap", new Dictionary<string, int> { ["v"] = 1 })]);
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }

    public void Push(long sequence, string key, int value) =>
        sink.Delta(sequence, new TestDelta(key, new Dictionary<string, int> { ["v"] = value }), key);

    public void Push(long sequence, string key, string path, int value) =>
        sink.Delta(sequence, new TestDelta(key, new Dictionary<string, int> { [path] = value }), key);
}

/// <summary>Real-time pauses for negative assertions (nothing happened), through the system time provider.</summary>
internal static class Real
{
    public static Task PauseAsync(int milliseconds = 100) => Task.Delay(TimeSpan.FromMilliseconds(milliseconds), TimeProvider.System, TestContext.Current.CancellationToken);

    /// <summary>Advances fake time one step at a time until <paramref name="condition"/> holds, giving background loops a moment to run after each step.</summary>
    public static async Task AdvanceUntilAsync(FakeTimeProvider time, TimeSpan step, Func<bool> condition, int maxSteps = 4000)
    {
        for (var i = 0; i < maxSteps && !condition(); i++)
        {
            time.Advance(step);
            await PauseAsync(5);
        }
    }
}

/// <summary>A connection on fake time with a recording client.</summary>
internal sealed class LiveHarness : IAsyncDisposable
{
    private readonly IMeterFactory _meters;
    private int _aborted;

    public LiveHarness(IEnumerable<ILiveTopic> topics, Action<LiveOptions>? configure = null, bool admin = false, DateTimeOffset? tokenExpiresAt = null, UserId? user = null, SessionId? session = null, string epoch = Epoch, ILogger? logger = null)
    {
        Time = TestTime.CreateProvider();
        Options = new LiveOptions();
        configure?.Invoke(Options);
        Sessions = new FakeSessions();
        _meters = new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>();
        var metrics = new LiveMetrics(_meters);
        Metrics = metrics;
        var claims = new AccessTokenClaims(user ?? UserId.New(), session ?? SessionId.New(), ClientKind.Desktop, null, admin, "en", "urn:test", "watchpoint", Time.GetUtcNow(), Time.GetUtcNow().AddMinutes(10), "jti");
        User = CurrentUser.Of(new FallbackPermissionEvaluator(), claims);
        Client = new RecordingClient();
        var deps = new LiveDependencies(topics.ToDictionary(t => t.Name, StringComparer.Ordinal), Options, Time, Sessions, logger ?? NullLogger.Instance, metrics, epoch,
            [new UnconfirmedSessionsGate(Sessions)]);
        Connection = new LiveConnection("c1", User, tokenExpiresAt ?? claims.ExpiresAt, Client, () => Interlocked.Exchange(ref _aborted, 1), deps);
        Connection.Start();
    }

    /// <summary>The feed epoch of the harness's process; resumes send it unless a test gives another one.</summary>
    public const string Epoch = "epoch-1";

    public FakeTimeProvider Time { get; }

    public LiveOptions Options { get; }

    public FakeSessions Sessions { get; }

    public LiveMetrics Metrics { get; }

    public ICurrentUser User { get; }

    public RecordingClient Client { get; }

    public LiveConnection Connection { get; }

    /// <summary>The subscriptions of <paramref name="topic"/> that the metrics count as active.</summary>
    public int ActiveSubscriptions(string topic)
    {
        var active = 0;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (ReferenceEquals(instrument.Meter.Scope, _meters) && instrument.Name == "watchpoint.api.live.subscriptions")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<int>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                active += tag.Value as string == topic ? value : 0;
            }
        });
        listener.Start();
        listener.RecordObservableInstruments();
        return active;
    }

    public bool Aborted => Volatile.Read(ref _aborted) != 0;

    public Task<SubscribeResult> SubscribeAsync(string topic, string? filter = null, string? id = "s1", long? resumeFrom = null, string? feedEpoch = Epoch) =>
        Connection.SubscribeAsync(new SubscriptionRequest(topic, filter, resumeFrom, id, feedEpoch), TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync()
    {
        await Connection.DisposeAsync();
        Metrics.Dispose();
    }
}
