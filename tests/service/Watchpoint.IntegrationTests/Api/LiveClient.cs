using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Api.Internal.Live;

namespace Watchpoint.IntegrationTests.Api;

/// <summary>A SignalR client of <c>/hub/v1</c> (MessagePack by default, JSON on request) that records what the server sends.</summary>
internal sealed class LiveClient : IAsyncDisposable
{
    private readonly object _lock = new();
    private readonly List<SnapshotMessage> _snapshots = [];
    private readonly List<(DeltaMessage Message, DateTimeOffset At)> _deltas = [];
    private readonly List<ResyncMessage> _resyncs = [];
    private readonly List<ClosingMessage> _closings = [];
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private LiveClient(HubConnection connection)
    {
        Connection = connection;
        connection.On<SnapshotMessage>("Snapshot", m => Add(_snapshots, m));
        connection.On<DeltaMessage>("Delta", m => Add(_deltas, (m, DateTimeOffset.UtcNow)));
        connection.On<ResyncMessage>("Resync", m => Add(_resyncs, m));
        connection.On<ClosingMessage>("Closing", m => Add(_closings, m));
        connection.Closed += _ =>
        {
            _closed.TrySetResult();
            return Task.CompletedTask;
        };
    }

    public HubConnection Connection { get; }

    public Task Closed => _closed.Task;

    public IReadOnlyList<ResyncMessage> Resyncs => Copy(_resyncs);

    public IReadOnlyList<ClosingMessage> Closings => Copy(_closings);

    // json: negotiates JSON instead of MessagePack. Server-Sent Events can't carry a binary protocol (a SignalR
    // transport limitation), so a client confined to it must pass true; the test host allows JSON for this
    // (Live:AllowJsonProtocol, spec API §8.1).
    public static async Task<LiveClient> StartAsync(Uri baseAddress, string token, HttpTransportType transports, CancellationToken ct, Func<string>? tokenProvider = null, bool json = false)
    {
        var builder = new HubConnectionBuilder()
            .WithUrl(new Uri(baseAddress, "hub/v1?v=1"), o =>
            {
                o.Transports = transports;
                o.AccessTokenProvider = () => Task.FromResult<string?>(tokenProvider?.Invoke() ?? token);
            });
        var connection = (json ? builder.AddJsonProtocol() : builder.AddMessagePackProtocol()).Build();
        var client = new LiveClient(connection);
        await connection.StartAsync(ct);
        return client;
    }

    /// <summary>The feed epoch of the last successful subscribe (API §8.4), to send back with a resume.</summary>
    public string? FeedEpoch { get; private set; }

    public async Task<SubscribeResult> SubscribeAsync(string topic, string filter, string id, CancellationToken ct, long? resumeFrom = null, string? feedEpoch = null)
    {
        var result = await Connection.InvokeAsync<SubscribeResult>("Subscribe", new SubscriptionRequest(topic, filter, resumeFrom, id, feedEpoch), ct);
        if (result.Error is null)
        {
            FeedEpoch = result.FeedEpoch;
        }

        return result;
    }

    /// <summary>The items of the complete snapshot of a subscription (every chunk received), or <see langword="null"/> while chunks are missing.</summary>
    public List<T>? SnapshotItems<T>(string subscription)
    {
        lock (_lock)
        {
            var chunks = _snapshots.Where(s => s.SubscriptionId == subscription).ToList();
            var last = chunks.LastOrDefault();
            if (last is null || chunks.Count(c => c.Sequence == last.Sequence) < last.ChunkCount)
            {
                return null;
            }

            return [.. chunks.Where(c => c.Sequence == last.Sequence).OrderBy(c => c.Chunk).SelectMany(c => LiveSerializer.Deserialize<T>(c.ItemsMsgPack))];
        }
    }

    public long? SnapshotSequence(string subscription)
    {
        lock (_lock)
        {
            return _snapshots.LastOrDefault(s => s.SubscriptionId == subscription)?.Sequence;
        }
    }

    public List<(long Sequence, T Item)> Deltas<T>(string subscription)
    {
        lock (_lock)
        {
            return [.. _deltas.Where(d => d.Message.SubscriptionId == subscription).SelectMany(d => LiveSerializer.Deserialize<T>(d.Message.ItemsMsgPack).Select(i => (d.Message.Sequence, i)))];
        }
    }

    /// <summary>The items of the deltas of a subscription, each with the time it arrived here.</summary>
    public List<(DateTimeOffset At, T Item)> Arrivals<T>(string subscription)
    {
        lock (_lock)
        {
            return [.. _deltas.Where(d => d.Message.SubscriptionId == subscription).SelectMany(d => LiveSerializer.Deserialize<T>(d.Message.ItemsMsgPack).Select(i => (d.At, i)))];
        }
    }

    public async ValueTask DisposeAsync() => await Connection.DisposeAsync();

    private List<T> Copy<T>(List<T> list)
    {
        lock (_lock)
        {
            return [.. list];
        }
    }

    private void Add<T>(List<T> list, T message)
    {
        lock (_lock)
        {
            list.Add(message);
        }
    }
}
