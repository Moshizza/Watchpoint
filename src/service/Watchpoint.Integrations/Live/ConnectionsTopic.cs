using System.Text.Json;
using MessagePack;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Integrations.Live;

/// <summary>Item of the <c>connections</c> topic (spec API §8.5): the live status of one connection (snapshot and delta).</summary>
/// <param name="Id">The connection.</param>
/// <param name="State">The state (<c>running</c>, <c>faulted</c>…, camel case).</param>
/// <param name="ReasonKey">The message key of the reason, when there is one.</param>
/// <param name="Since">When the state was entered.</param>
/// <param name="RestartCount">How many times the connector was restarted after a fault.</param>
/// <param name="LastConnectedAt">When the connector last reported connected.</param>
[MessagePackObject]
public sealed record ConnectionStatusItem(
    [property: Key(0)] Guid Id,
    [property: Key(1)] string State,
    [property: Key(2)] string? ReasonKey,
    [property: Key(3)] DateTimeOffset Since,
    [property: Key(4)] int RestartCount,
    [property: Key(5)] DateTimeOffset? LastConnectedAt) : ILiveDeltaItem
{
    /// <inheritdoc />
    public object Merge(object later) => later;
}

/// <summary>The connection statuses the <c>connections</c> topic needs (the manager in production).</summary>
internal interface IConnectionStatusFeed
{
    IReadOnlyList<ConnectionStatus> Statuses();

    event EventHandler<ConnectionStatusChangedEventArgs>? StatusChanged;
}

internal sealed class ConnectionManagerStatusFeed(IConnectionManager manager) : IConnectionStatusFeed
{
    public IReadOnlyList<ConnectionStatus> Statuses() => [.. manager.List().Select(c => manager.GetStatus(c.Id))];

    public event EventHandler<ConnectionStatusChangedEventArgs>? StatusChanged
    {
        add => manager.StatusChanged += value;
        remove => manager.StatusChanged -= value;
    }
}

/// <summary>
/// The <c>connections</c> topic (spec API §8.5): filter <c>{}</c> (every connection) or <c>{ "ids": [...] }</c>; needs the
/// configuration permission; a delta per status change. Per-node sequence: no resume, always a snapshot.
/// </summary>
internal sealed class ConnectionsTopic(IConnectionStatusFeed feed) : ILiveTopic
{
    private readonly IConnectionStatusFeed _feed = feed;
    private long _sequence;

    public string Name => "connections";

    public PermissionCode? Permission => PermissionCode.FromTrusted(ConnectionEndpoints.ViewPermission);

    public bool Coalescable => true;

    public int? MaxPerConnection => null;

    public ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct)
    {
        var ids = ParseIds(filter, out var error);
        return ValueTask.FromResult(error is null
            ? Result.Success<ILiveSubscription>(new Subscription(this, ids, sink))
            : (Result<ILiveSubscription>)error);
    }

    private static HashSet<Guid>? ParseIds(JsonElement filter, out Error? error)
    {
        error = null;
        if (!filter.TryGetProperty("ids", out var array))
        {
            return null;
        }

        var ids = new HashSet<Guid>();
        if (array.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in array.EnumerateArray())
            {
                if (element.ValueKind == JsonValueKind.String && Guid.TryParse(element.GetString(), out var id))
                {
                    ids.Add(id);
                    continue;
                }

                break;
            }

            if (ids.Count == array.GetArrayLength())
            {
                return ids;
            }
        }

        error = ApiErrors.LiveFilterInvalid([FieldError.Create("/ids", CommonErrorCodes.ValueInvalidFormat, ("expected", "array of uuid"))]);
        return null;
    }

    private static ConnectionStatusItem ToItem(ConnectionStatus s) =>
        new(s.Id.Value, JsonNamingPolicy.CamelCase.ConvertName(s.State.ToString()), s.Reason?.Key, s.Since, s.RestartCount, s.LastConnectedAt);

    private sealed class Subscription(ConnectionsTopic topic, HashSet<Guid>? initial, ILiveSink sink) : ILiveSubscription
    {
        private HashSet<Guid>? _ids = initial;

        public ValueTask<SubscribeOutcome> StartAsync(CancellationToken ct)
        {
            topic._feed.StatusChanged += OnChanged;
            return ValueTask.FromResult(new SubscribeOutcome(false, SendSnapshot()));
        }

        public ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct)
        {
            var ids = ParseIds(filter, out var error);
            if (error is not null)
            {
                return ValueTask.FromResult<Result>(error);
            }

            Volatile.Write(ref _ids, ids);
            sink.Resync("filterInvalidated");
            SendSnapshot();
            return ValueTask.FromResult(Result.Success());
        }

        public ValueTask ResyncAsync(string reason, CancellationToken ct)
        {
            sink.Resync(reason);
            SendSnapshot();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            topic._feed.StatusChanged -= OnChanged;
            return ValueTask.CompletedTask;
        }

        private long SendSnapshot()
        {
            var sequence = Interlocked.Read(ref topic._sequence);
            var ids = Volatile.Read(ref _ids);
            sink.SendSnapshot(sequence, [.. topic._feed.Statuses().Where(s => ids is null || ids.Contains(s.Id.Value)).Select(s => (object)ToItem(s))]);
            return sequence;
        }

        private void OnChanged(object? sender, ConnectionStatusChangedEventArgs e)
        {
            var ids = Volatile.Read(ref _ids);
            if (ids is null || ids.Contains(e.Status.Id.Value))
            {
                sink.Delta(Interlocked.Increment(ref topic._sequence), ToItem(e.Status), e.Status.Id.Value.ToString("N"));
            }
        }
    }
}
