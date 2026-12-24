using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Api.Internal.Live;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Api;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Live;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Testing.Async;
using Xunit;
using CurrentUser = Watchpoint.Api.Internal.Auth.CurrentUser;

namespace Watchpoint.IntegrationTests.Api;

/// <summary>
/// An open list ends when the right to view it is lost, by a removed grant or by the end of its schedule (API §8.6):
/// the real topics <c>connections</c>, <c>hosts</c> and <c>health</c> on a live connection.
/// </summary>
public sealed class LivePermissionLostTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("connections")]
    [InlineData("hosts")]
    [InlineData("health")]
    public async Task API_U_070_A_removed_grant_ends_the_subscription(string topic)
    {
        await using var h = new Harness(topic);
        await h.SubscribeAsync();

        h.Rights.Until = null;
        h.Connections.RightsChanged(h.User.UserId);

        await h.ShouldHaveEndedAsync();
    }

    [Theory]
    [InlineData("connections")]
    [InlineData("hosts")]
    [InlineData("health")]
    public async Task API_U_071_A_grant_ended_by_its_schedule_ends_the_subscription(string topic)
    {
        await using var h = new Harness(topic);
        h.Rights.Until = h.Time.GetUtcNow().AddMinutes(1);
        await h.SubscribeAsync();

        // No rights.changed: nothing but the clock tells that the schedule ended.
        h.Time.Advance(TimeSpan.FromMinutes(1));
        await Eventually.UntilAsync(
            () =>
            {
                h.Time.Advance(TimeSpan.FromSeconds(1));
                return h.Client.Resyncs.Count > 0;
            }, because: "the end of the subscription", ct: Ct);

        await h.ShouldHaveEndedAsync();
    }

    [Theory]
    [InlineData("connections")]
    [InlineData("hosts")]
    [InlineData("health")]
    public async Task API_U_072_A_right_gained_back_can_be_subscribed_again(string topic)
    {
        await using var h = new Harness(topic);
        await h.SubscribeAsync();
        h.Rights.Until = null;
        h.Connections.RightsChanged(h.User.UserId);
        await h.ShouldHaveEndedAsync();
        (await h.TrySubscribeAsync()).Error.ShouldNotBeNull().Code.ShouldBe("common.forbidden");

        h.Rights.Until = DateTimeOffset.MaxValue;
        h.Client.Clear();
        await h.SubscribeAsync();
        h.Change();

        await Eventually.UntilAsync(() => h.Client.Deltas > 0, because: "a delta of the new subscription", ct: Ct);
    }

    [Theory]
    [InlineData("connections")]
    [InlineData("hosts")]
    [InlineData("health")]
    public async Task API_U_073_A_rights_change_that_keeps_the_right_resyncs(string topic)
    {
        await using var h = new Harness(topic);
        await h.SubscribeAsync();

        h.Connections.RightsChanged(h.User.UserId);

        await Eventually.UntilAsync(() => h.Client.Snapshots == 2, because: "a new snapshot", ct: Ct);
        h.Client.Resyncs.ShouldBe(["rightsChanged"]);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly ServiceProvider _services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        private readonly LiveMetrics _metrics;
        private readonly LiveConnection _connection;
        private readonly string _topic;

        public Harness(string topic)
        {
            _topic = topic;
            Time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));
            Rights = new Rights(Time);
            _metrics = new LiveMetrics(_services.GetRequiredService<IMeterFactory>());
            var claims = new AccessTokenClaims(UserId.New(), SessionId.New(), ClientKind.Desktop, null, false, "en", "urn:test", "watchpoint",
                Time.GetUtcNow(), Time.GetUtcNow().AddDays(1), "jti");
            User = CurrentUser.Of(Rights, claims);

            var (live, change) = Topic(topic);
            Change = change;
            var options = new LiveOptions();
            var dependencies = new LiveDependencies(new Dictionary<string, ILiveTopic> { [live.Name] = live }, options, Time, new Sessions(),
                NullLogger.Instance, _metrics, "epoch");
            _connection = new LiveConnection("c1", User, claims.ExpiresAt, Client, () => { }, dependencies);
            _connection.Start();
            Connections = new LiveConnections(options, _metrics);
            Connections.TryAdd(_connection).ShouldBeTrue();
        }

        public FakeTimeProvider Time { get; }

        public Rights Rights { get; }

        public CurrentUser User { get; }

        public RecordingClient Client { get; } = new();

        public LiveConnections Connections { get; }

        /// <summary>Changes what the topic shows.</summary>
        public Action Change { get; }

        public Task<SubscribeResult> TrySubscribeAsync() => _connection.SubscribeAsync(new SubscriptionRequest(_topic, null, null, "s1", null), Ct);

        public async Task SubscribeAsync()
        {
            (await TrySubscribeAsync()).Error.ShouldBeNull();
            await Eventually.UntilAsync(() => Client.Snapshots > 0, because: "the snapshot", ct: Ct);
        }

        /// <summary>The client is told why, and nothing of the topic follows.</summary>
        public async Task ShouldHaveEndedAsync()
        {
            await Eventually.UntilAsync(() => Client.Resyncs.Count > 0, because: "the end of the subscription", ct: Ct);
            var snapshots = Client.Snapshots;
            Change();
            (await _connection.UpdateAsync("s1", new SubscriptionRequest(_topic, "{}", null, "s1", null), Ct))
                .Error.ShouldNotBeNull().Code.ShouldBe("api.live.subscription_unknown");
            await Task.Delay(TimeSpan.FromMilliseconds(200), TimeProvider.System, Ct);
            Client.Resyncs.ShouldBe(["common.forbidden"]);
            Client.Snapshots.ShouldBe(snapshots);
            Client.Deltas.ShouldBe(0);
        }

        public async ValueTask DisposeAsync()
        {
            await _connection.DisposeAsync();
            _metrics.Dispose();
            await _services.DisposeAsync();
        }

        private static (ILiveTopic Topic, Action Change) Topic(string name)
        {
            switch (name)
            {
                case "connections":
                    var feed = new Feed();
                    return (new ConnectionsTopic(feed), feed.Change);
                case "hosts":
                    var hosts = new Hosts();
                    return (new HostsTopic(hosts), hosts.Change);
                default:
                    var state = new HealthLiveState();
                    var snapshot = new HealthSnapshot(DateTimeOffset.UnixEpoch, HealthStatus.Ok, [], [], []);
                    state.Publish(snapshot);
                    return (new Sendable(new HealthTopic(state, null!)), () =>
                    {
                        // Another state each time, so that each publication is a change.
                        snapshot = snapshot with { Overall = snapshot.Overall == HealthStatus.Ok ? HealthStatus.Error : HealthStatus.Ok };
                        state.Publish(snapshot);
                    });
            }
        }
    }

    /// <summary>
    /// The health topic with a placeholder for each item: the health documents have no MessagePack form yet, so the hub cannot
    /// send them. Permission and subscription are those of the real topic.
    /// </summary>
    private sealed class Sendable(ILiveTopic inner) : ILiveTopic
    {
        public string Name => inner.Name;

        public PermissionCode? Permission => inner.Permission;

        public bool FiltersByRights => inner.FiltersByRights;

        public bool Coalescable => inner.Coalescable;

        public int? MaxPerConnection => inner.MaxPerConnection;

        public ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct) =>
            inner.CreateAsync(user, filter, resumeFrom, new PlaceholderSink(sink), ct);
    }

    private sealed class PlaceholderSink(ILiveSink inner) : ILiveSink
    {
        public string SubscriptionId => inner.SubscriptionId;

        public void Snapshot(long sequence, IReadOnlyList<object> items, bool last) => inner.Snapshot(sequence, [.. items.Select(_ => (object)"item")], last);

        public void Delta(long sequence, object item, string? coalesceKey) => inner.Delta(sequence, "item", coalesceKey);

        public void Resync(string reason) => inner.Resync(reason);
    }

    /// <summary>One permission, held up to a moment: <see langword="null"/> when the grant is removed.</summary>
    private sealed class Rights(TimeProvider time) : IPermissionEvaluator
    {
        public DateTimeOffset? Until { get; set; } = DateTimeOffset.MaxValue;

        public ValueTask<bool> HasPermissionAsync(ICurrentUser user, PermissionCode permission, CancellationToken ct) =>
            ValueTask.FromResult(Until is { } until && time.GetUtcNow() < until);

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(ICurrentUser user, PermissionCode permission, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class Sessions : ISessionRegistry
    {
        public bool IsRevoked(SessionId id) => false;

        public void Touch(SessionId id)
        {
        }

        public IReadOnlyList<Session> ListActive(SessionQuery query) => [];

        public Task<Result<Session>> GetAsync(SessionId id, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> RevokeAsync(SessionId id, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RevokeAllAsync(UserId user, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RevokeWhereAsync(Func<Session, bool> predicate, string reason, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Feed : IConnectionStatusFeed
    {
        private readonly ConnectionStatus _status = new(ConnectionId.New(), ConnectionState.Connected, null, DateTimeOffset.UnixEpoch, 0, null, ConnectionCounters.Zero);

        public event EventHandler<ConnectionStatusChangedEventArgs>? StatusChanged;

        public IReadOnlyList<ConnectionStatus> Statuses() => [_status];

        public void Change() =>
            StatusChanged?.Invoke(this, new ConnectionStatusChangedEventArgs(ConnectionState.Connected, _status with { State = ConnectionState.Faulted }));
    }

    private sealed class Hosts : IHostRegistry
    {
        private readonly HostInfo _host = new(HostId.New(), HostKind.Remote, LocalizedName.Of("host"), HostState.Ready, null, null, null, null, null, [], null, null, null, true);

        public event Action<HostInfo>? Changed;

        public IReadOnlyList<HostInfo> All => [_host];

        public void Change() => Changed?.Invoke(_host);

        public Result<HostInfo> Get(HostId id) => _host;

        public Task<Result> RestartAsync(HostId id, UserId actor, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> SetEnabledAsync(HostId id, bool enabled, UserId actor, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<HostInfo>> UpdateAsync(HostId id, HostUpdate update, long? expectedVersion, UserId actor, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> DeleteAsync(HostId id, UserId actor, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<IReadOnlyList<HostTimelineEntry>>> TimelineAsync(HostId id, DateTimeOffset from, DateTimeOffset until, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingClient : ILiveHubClient
    {
        private readonly List<object> _messages = [];

        public int Snapshots => Of<SnapshotMessage>().Count;

        public int Deltas => Of<DeltaMessage>().Count;

        public IReadOnlyList<string> Resyncs => [.. Of<ResyncMessage>().Select(m => m.Reason)];

        public void Clear()
        {
            lock (_messages)
            {
                _messages.Clear();
            }
        }

        public Task Snapshot(SnapshotMessage message) => Add(message);

        public Task Delta(DeltaMessage message) => Add(message);

        public Task Resync(ResyncMessage message) => Add(message);

        public Task Notice(NoticeMessage message) => Add(message);

        public Task Closing(ClosingMessage message) => Add(message);

        private List<T> Of<T>()
        {
            lock (_messages)
            {
                return [.. _messages.OfType<T>()];
            }
        }

        private Task Add(object message)
        {
            lock (_messages)
            {
                _messages.Add(message);
            }

            return Task.CompletedTask;
        }
    }
}
