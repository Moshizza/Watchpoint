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
/// <param name="membership">The members: a change of them ends what was counted before.</param>
public sealed partial class EventLogCopiesService(
    NatsProcessSpecFactory factory,
    NodeSettings settings,
    IClusterPeers peers,
    ClusterSettings cluster,
    IConfiguration configuration,
    ILeaseGate gate,
    TimeProvider time,
    ILogger<EventLogCopiesService> logger,
    IClusterMembership? membership = null) : BackgroundService, IEventLogServers, IEventLogCopies
{
    private const string LeaseName = "event-log-copies";
    private const string BucketPrefix = "KV_";

    // Files on their way between the nodes (CLU §10): one copy on purpose, and nothing is lost with it.
    private const string TransportPrefix = "OBJ_";
    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(20);

    /// <summary>From one count to the next, and after one that found nothing: at the start the server may not be there yet.</summary>
    private static readonly TimeSpan _readInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _readAgain = TimeSpan.FromSeconds(2);

    private readonly LogCopiesSnapshot _snapshot = new(time);
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly int? _logCopies = configuration.GetValue<int?>("Log:Replicas");
    private string? _lastFailure;
    private bool _holdsLog;

    /// <inheritdoc />
    public async ValueTask<int?> CountAsync(CancellationToken ct) =>
        settings.Nats.Mode != NatsMode.Bundled || (settings.Nats.Routes.Count > 0 && !factory.ChecksPeers) ? null
        : !factory.ChecksPeers ? 1
        : await peers.CountServersAsync(ct).ConfigureAwait(false) ?? 1;

    /// <inheritdoc />
    public LogCopies? Latest => _snapshot.Latest;

    /// <summary>Counts the copies now, and keeps what it found for <see cref="Latest"/>.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The copies, or <see langword="null"/> when they cannot be counted.</returns>
    internal async Task<LogCopies?> ReadAsync(CancellationToken ct)
    {
        var count = _snapshot.Begin();

        // A count that takes longer than it may be old is of no use.
        using var limit = new CancellationTokenSource(LogCopiesSnapshot.MaxAge, time);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        LogCopies? copies;
        try
        {
            copies = await CountCopiesAsync(read.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NatsException or InvalidOperationException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            copies = null;
        }

        _snapshot.Keep(count, copies);
        return copies;
    }

    private async Task<LogCopies> CountCopiesAsync(CancellationToken ct)
    {
        var onNodes = settings.Nats.Mode == NatsMode.Bundled;
        await using var api = new JetStreamApi(factory.Endpoint(), "watchpoint-copies");
        var copies = new List<LogCopy>();

        // A stream whose server does not answer is in the list too, with no complete copy.
        foreach (var stream in (await api.ListAsync(ct).ConfigureAwait(false)).Where(s => !s.Name.StartsWith(TransportPrefix, StringComparison.Ordinal)))
        {
            copies.Add(new LogCopy(stream.Name, stream.Replicas, stream.Complete));

            // A record without the position of who reads it is half a copy: the consumer stops with its only server.
            copies.AddRange((await api.ConsumerCopiesAsync(stream.Name, ct).ConfigureAwait(false))
                .Select(c => new LogCopy($"{stream.Name} {c.Name}", c.Replicas > 0 ? c.Replicas : stream.Replicas, c.Complete)));
        }

        if (!onNodes)
        {
            return new LogCopies(0, [], new Dictionary<Guid, string>(), copies);
        }

        if (factory.ChecksPeers)
        {
            var answering = await peers.ServersAnsweringAsync(ct).ConfigureAwait(false);
            var count = answering is null ? null : await peers.CountServersAsync(ct).ConfigureAwait(false);
            return new LogCopies(count, answering ?? new HashSet<string>(), peers.Known.ToDictionary(p => p.Id, p => p.Server), copies);
        }

        // A server on its own is this node's. With routes written by hand nobody here knows the others.
        return new LogCopies(settings.Nats.Routes.Count > 0 ? null : 1, [factory.ServerName],
            new Dictionary<Guid, string> { [settings.Node.Id] = factory.ServerName }, copies);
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
        if (membership is null)
        {
            await Task.WhenAll(KeepRaisingAsync(stoppingToken), KeepCountingAsync(stoppingToken)).ConfigureAwait(false);
            return;
        }

        void Changed(MembershipChange change) => MembersChanged();
        void Quorum(bool has) => MembersChanged();
        membership.Changed += Changed;
        membership.QuorumChanged += Quorum;
        try
        {
            await Task.WhenAll(KeepRaisingAsync(stoppingToken), KeepCountingAsync(stoppingToken)).ConfigureAwait(false);
        }
        finally
        {
            membership.Changed -= Changed;
            membership.QuorumChanged -= Quorum;
        }
    }

    /// <summary>Every node counts for itself: what it shows of the copies does not depend on the node that raises them.</summary>
    private async Task KeepCountingAsync(CancellationToken stoppingToken)
    {
        string? last = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var changed = Volatile.Read(ref _changed).Task;
            var began = time.GetTimestamp();
            var found = false;
            try
            {
                // Before it is counted: what is counted then has it.
                await TakeLogAsync(stoppingToken).ConfigureAwait(false);
                found = await ReadAsync(stoppingToken).ConfigureAwait(false) is not null;
                last = null;
            }
#pragma warning disable CA1031 // Whatever it is, for example an answer that lacks a field: said once, the copies are unknown, and they are counted again.
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                _snapshot.Outdate();
                if (ex.Message != last)
                {
                    last = ex.Message;
                    LogNotCounted(logger, ex.Message);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var wait = (found ? _readInterval : _readAgain) - time.GetElapsedTime(began);
            try
            {
                // Sooner when the members changed.
                await changed.WaitAsync(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, time, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // It is time, or the host stops.
            }
        }
    }

    /// <summary>The server of this node gets its part of the event log as soon as there are three (CLU §4.5).</summary>
    private async Task TakeLogAsync(CancellationToken ct)
    {
        if (_holdsLog)
        {
            return;
        }

        var before = factory.HoldsLog;
        try
        {
            _holdsLog = await peers.TakeLogAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NatsException or TimeoutException or InvalidOperationException or IOException)
        {
            LogNotTaken(logger, ex.Message);
        }

        if (_holdsLog && !before)
        {
            LogTaken(logger, factory.ServerName);
        }
    }

    /// <summary>A node joined, left, stopped answering or is drained: what was counted before is of a state that is over.</summary>
    private void MembersChanged()
    {
        _snapshot.Outdate();
        Interlocked.Exchange(ref _changed, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    private async Task KeepRaisingAsync(CancellationToken stoppingToken)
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

    [LoggerMessage(EventId = 1186, Level = LogLevel.Warning, Message = "The copies of the event log cannot be counted: {Reason}")]
    private static partial void LogNotCounted(ILogger logger, string reason);

    [LoggerMessage(EventId = 1189, Level = LogLevel.Information, Message = "There are three event log servers: this node's, {Server}, gets its part of the event log")]
    private static partial void LogTaken(ILogger logger, string server);

    [LoggerMessage(EventId = 1190, Level = LogLevel.Warning, Message = "The event log server of this node did not take its part of the event log, tried again: {Reason}")]
    private static partial void LogNotTaken(ILogger logger, string reason);

    [LoggerMessage(EventId = 1171, Level = LogLevel.Warning, Message = "The event log has fewer copies than there are servers for; tried again every 30 s: {Reason}")]
    private static partial void LogNotRaised(ILogger logger, string reason);
}
