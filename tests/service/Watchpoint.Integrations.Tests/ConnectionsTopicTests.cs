using System.Text.Json;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Live;
using Watchpoint.Kernel.Ids;
using Watchpoint.Testing.Live;

namespace Watchpoint.Integrations.Tests;

public sealed class ConnectionsTopicTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task API_U_052_Connections_topic_needs_the_config_permission_and_pushes_status_changes()
    {
        var first = ConnectionId.New();
        var second = ConnectionId.New();
        var feed = new Feed([Status(first, ConnectionState.Connected), Status(second, ConnectionState.Faulted)]);
        var topic = new ConnectionsTopic(feed);
        var sink = new Sink();

        topic.Permission.ShouldBe(PermissionCode.FromTrusted("config.integrations.view"));
        var created = await topic.CreateAsync(new User(), JsonDocument.Parse("{}").RootElement, null, sink, Ct);
        var subscription = created.Value;
        await subscription.StartAsync(Ct);
        feed.Raise(Status(first, ConnectionState.Stopping));
        await subscription.SettledAsync();

        sink.Snapshot.Cast<ConnectionStatusItem>().Select(i => (i.Id, i.State)).ShouldBe([(first.Value, "connected"), (second.Value, "faulted")]);
        var delta = sink.Deltas.Single();
        ((ConnectionStatusItem)delta.Item).State.ShouldBe("stopping");
        delta.Key.ShouldBe(first.Value.ToString("N"));

        await subscription.DisposeAsync();
        feed.Raise(Status(first, ConnectionState.Connected));
        sink.Deltas.Count.ShouldBe(1);

        var filtered = await topic.CreateAsync(new User(), JsonDocument.Parse($$$"""{"ids":["{{{second.Value}}}"]}""").RootElement, null, new Sink(), Ct);
        filtered.IsSuccess.ShouldBeTrue();
        (await topic.CreateAsync(new User(), JsonDocument.Parse("""{"ids":["x"]}""").RootElement, null, new Sink(), Ct)).IsSuccess.ShouldBeFalse();
    }

    private static ConnectionStatus Status(ConnectionId id, ConnectionState state) =>
        new(id, state, null, DateTimeOffset.UnixEpoch, 0, null, ConnectionCounters.Zero);

    private sealed class Feed(IReadOnlyList<ConnectionStatus> statuses) : IConnectionStatusFeed
    {
        public event EventHandler<ConnectionStatusChangedEventArgs>? StatusChanged;

        public IReadOnlyList<ConnectionStatus> Statuses() => statuses;

        public void Raise(ConnectionStatus status) => StatusChanged?.Invoke(this, new ConnectionStatusChangedEventArgs(ConnectionState.Connected, status));
    }

    private sealed class Sink : ILiveSink
    {
        public string SubscriptionId => "s";

        public List<object> Snapshot { get; } = [];

        public List<(long Sequence, object Item, string? Key)> Deltas { get; } = [];

        void ILiveSink.Snapshot(long sequence, IReadOnlyList<object> items, bool last) => Snapshot.AddRange(items);

        public void Delta(long sequence, object item, string? coalesceKey) => Deltas.Add((sequence, item, coalesceKey));

        public void Resync(string reason)
        {
        }
    }

    private sealed class User : ICurrentUser
    {
        public bool IsAuthenticated => true;

        public UserId UserId => default;

        public SessionId SessionId => default;

        public ClientKind ClientKind => ClientKind.Desktop;

        public bool IsAdministrator => true;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(true);

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult<IVisibleScope>(EverythingScope.Instance);
    }
}
