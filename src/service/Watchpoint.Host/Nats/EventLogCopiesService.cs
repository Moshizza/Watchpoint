using System.Text.Json;
using System.Text.Json.Nodes;
using NATS.Client.Core;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Hosting;
using Watchpoint.Kernel.Time;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Host.Nats;

/// <summary>
/// The copies of the event log and of the buckets follow the number of servers (spec CLU §4.4): one node raises them when the third server is there, and asks
/// again until every stream has them. Never lowers one.
/// </summary>
/// <param name="factory">What this node's server is.</param>
/// <param name="settings">The node settings.</param>
/// <param name="peers">Counts the servers.</param>
/// <param name="cluster">The copies of the buckets.</param>
/// <param name="configuration">The copies of the streams: <c>Log:Replicas</c>.</param>
/// <param name="gate">One node at a time.</param>
/// <param name="time">The time.</param>
/// <param name="logger">The logger.</param>
public sealed partial class EventLogCopiesService(
    NatsProcessSpecFactory factory,
    NodeSettings settings,
    IClusterPeers peers,
    ClusterSettings cluster,
    IConfiguration configuration,
    ILeaseGate gate,
    TimeProvider time,
    ILogger<EventLogCopiesService> logger) : BackgroundService, IEventLogServers
{
    private const string LeaseName = "event-log-copies";
    private const string BucketPrefix = "KV_";

    // Files on their way between the nodes (CLU §10): one copy on purpose, and nothing is lost with it.
    private const string TransportPrefix = "OBJ_";
    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(20);
    private readonly int? _logCopies = configuration.GetValue<int?>("Log:Replicas");
    private string? _lastFailure;

    /// <inheritdoc />
    public async ValueTask<int?> CountAsync(CancellationToken ct) =>
        settings.Nats.Mode != NatsMode.Bundled || (settings.Nats.Routes.Count > 0 && !factory.ChecksPeers) ? null
        : !factory.ChecksPeers ? 1
        : await peers.CountServersAsync(ct).ConfigureAwait(false) ?? 1;

    /// <summary>The fewest complete copies any stream has, with the positions of its durable consumers.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The copies, or <see langword="null"/> when the log does not answer.</returns>
    public async ValueTask<int?> FewestCopiesAsync(CancellationToken ct)
    {
        try
        {
            await using var api = new JetStreamApi(factory.Endpoint(), "watchpoint-copies");
            var streams = await api.ListAsync(ct).ConfigureAwait(false);
            int? fewest = null;
            foreach (var stream in streams.Where(s => !s.Name.StartsWith(TransportPrefix, StringComparison.Ordinal)))
            {
                // A record without the position of who reads it is half a copy: the consumer stops with its only server.
                var copies = Math.Min(stream.UpToDate, await api.ConsumerCopiesAsync(stream.Name, ct).ConfigureAwait(false) ?? int.MaxValue);
                fewest = Math.Min(copies, fewest ?? int.MaxValue);
            }

            return fewest;
        }
        catch (Exception ex) when (ex is NatsException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Raises what has fewer copies than there are servers for, the small streams first.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Whether every stream has them.</returns>
    internal async Task<bool> RaiseAsync(CancellationToken ct)
    {
        if (await CountAsync(ct).ConfigureAwait(false) is not { } servers)
        {
            return true;
        }

        await using var api = new JetStreamApi(factory.Endpoint(), "watchpoint-copies");
        var all = true;
        foreach (var stream in (await api.ListAsync(ct).ConfigureAwait(false)).Where(s => !s.Name.StartsWith(TransportPrefix, StringComparison.Ordinal)).OrderBy(s => s.Bytes))
        {
            // A smaller setting is applied by whoever creates the stream, at the start.
            var wanted = EventLogCopies.For(stream.Name.StartsWith(BucketPrefix, StringComparison.Ordinal) ? cluster.Replicas : _logCopies, servers, stream.Replicas);
            if (wanted <= stream.Replicas)
            {
                continue;
            }

            all = false;
            var config = JsonNode.Parse(stream.Config.GetRawText())!.AsObject();
            config["num_replicas"] = wanted;
            try
            {
                await api.RequestAsync("$JS.API.STREAM.UPDATE." + stream.Name, JsonSerializer.SerializeToUtf8Bytes(config), _timeout, ct).ConfigureAwait(false);
                LogRaised(logger, stream.Name, stream.Replicas, wanted);
            }
            catch (Exception ex) when (ex is NatsException or InvalidOperationException)
            {
                // Not enough servers answer, or one has no room: the others may work, and this one is asked for again.
                Say(stream.Name + ": " + ex.Message);
            }
        }

        return all;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var held = await gate.WaitUntilHeldAsync(LeaseName, stoppingToken).ConfigureAwait(false);
                using var run = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, held);
                while (true)
                {
                    try
                    {
                        if (await RaiseAsync(run.Token).ConfigureAwait(false))
                        {
                            _lastFailure = null;
                        }
                    }
#pragma warning disable CA1031 // Whatever it is, for example an answer that lacks a field: said, and tried again. It must not end the host.
                    catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
                    {
                        Say(ex.Message);
                    }

                    await Task.Delay(_interval, time, run.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Stopping, or another node does it now.
            }
        }
    }

    /// <summary>Once for each reason, not every half minute.</summary>
    private void Say(string failure)
    {
        if (failure != _lastFailure)
        {
            _lastFailure = failure;
            LogNotRaised(logger, failure);
        }
    }

    [LoggerMessage(EventId = 1170, Level = LogLevel.Information, Message = "The stream {Stream} gets {Copies} copies instead of {Before}")]
    private static partial void LogRaised(ILogger logger, string stream, int before, int copies);

    [LoggerMessage(EventId = 1171, Level = LogLevel.Warning, Message = "The event log has fewer copies than there are servers for; tried again every 30 s: {Reason}")]
    private static partial void LogNotRaised(ILogger logger, string reason);
}
