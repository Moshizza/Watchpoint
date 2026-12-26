using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Hosting.Systemd;
using NATS.Client.Core;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Hosting;
using Watchpoint.Hosting.Supervision;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Host.Nats;

/// <summary>What health says about the event log of the first node of a cluster (spec CLU §4.3).</summary>
public interface IFirstNodeStatus
{
    /// <summary>Gets why the node still runs with the event log of a single node, or <see langword="null"/>.</summary>
    FirstNodeProblem? Problem { get; }

    /// <summary>Gets the size of the event log of before, while it is kept, or <see langword="null"/>.</summary>
    long? OldLogBytes { get; }
}

/// <summary>Why the event log was not made ready for a cluster.</summary>
/// <param name="NeededBytes">The free disk space it needs, when that is the reason.</param>
/// <param name="FreeBytes">The free disk space there is.</param>
public sealed record FirstNodeProblem(long? NeededBytes, long? FreeBytes);

/// <summary>
/// Makes a single node the first one of a cluster (spec CLU §4.3). A server that becomes a cluster member does not find the streams of a single server, so
/// the log is copied once, before the server starts, from the old store to a new one that belongs to a cluster of one: by the server's own snapshot and
/// restore, without a file between them. Numbers, holes and positions of the consumers stay; only the creation time of the streams changes.
/// </summary>
/// <remarks>
/// What is on disk says how far it is, so a start that is cut off at any point is finished or begun again by the next one:
/// nothing yet or only <c>store-new</c>: begin again; phase <c>switching</c> (written when the copy is complete, compared and flushed): finish the renames;
/// phase <c>done</c>. The old store is renamed, never changed, and goes at a later start that found the new one complete.
/// </remarks>
public sealed partial class FirstNodeConversion : IEventLogMoves, IFirstNodeStatus
{
    private const string OldServer = "nats-old";
    private const string NewServer = "nats-new";
    private const string Helper = "nats-helper";
    private const int ChunkBytes = 512 * 1024;

    /// <summary>For the servers that only copy: what the streams reserve must fit whatever the disk has now.</summary>
    private const long NoLimit = 1L << 50;

    /// <summary>How long systemd is asked to wait, again and again.</summary>
    private static readonly TimeSpan _extension = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan _progressInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _requestTimeout = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _consumerTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _formTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Once, 30 s after its start, a cluster server deletes the consumers it knows no assignment of, those of a stream that is being restored too (measured,
    /// 2.15.2: "Detected orphaned durable consumer"). No restore may run at that moment.
    /// </summary>
    private static readonly TimeSpan _cleanup = TimeSpan.FromSeconds(40);

    /// <summary>How much is copied before that moment for sure, also by a slow disk.</summary>
    private const long SurelyCopiedPerSecond = 20L << 20;

    /// <summary>The end of a restore checks the whole stream.</summary>
    private static readonly TimeSpan _finishTimeout = TimeSpan.FromMinutes(30);

    private readonly NatsProcessSpecFactory _factory;
    private readonly NodeSettings _settings;
    private readonly ISupervisor _supervisor;
    private readonly ISystemdNotifier _systemd;
    private readonly TimeProvider _time;
    private readonly ILogger<FirstNodeConversion> _logger;
    private readonly Lazy<Dictionary<string, Moved>> _moves;
    private bool _convertedNow;
    private long _copied;
    private long _total;

    /// <summary>Initializes a new instance of the <see cref="FirstNodeConversion"/> class.</summary>
    /// <param name="factory">The files and settings of the server.</param>
    /// <param name="settings">The node settings.</param>
    /// <param name="supervisor">Runs the servers.</param>
    /// <param name="systemd">Told that the start takes longer.</param>
    /// <param name="time">The time.</param>
    /// <param name="logger">The logger.</param>
    public FirstNodeConversion(NatsProcessSpecFactory factory, NodeSettings settings, ISupervisor supervisor, ISystemdNotifier systemd, TimeProvider time,
        ILogger<FirstNodeConversion> logger)
    {
        (_factory, _settings, _supervisor, _systemd, _time, _logger) = (factory, settings, supervisor, systemd, time, logger);
        _moves = new(() => ReadState() is { Phase: Phase.Done } state ? state.Streams.ToDictionary(s => s.Name, StringComparer.Ordinal) : []);
    }

    /// <inheritdoc />
    public FirstNodeProblem? Problem { get; private set; }

    /// <inheritdoc />
    public long? OldLogBytes { get; private set; }

    /// <summary>Gets the path of what is known about the conversion.</summary>
    internal string StatePath => Path.Combine(_factory.StorePath, "first-node.json");

    /// <summary>Gets the folder the new store is built in.</summary>
    internal string NewPath => Path.Combine(_factory.StorePath, "store-new");

    /// <summary>Gets the folder of the store of before.</summary>
    internal string OldPath => Path.Combine(_factory.StorePath, "store-single");

    private string HelperPath => Path.Combine(_factory.StorePath, "store-helper");

    /// <inheritdoc />
    public bool IsSameStream(string stream, long before, long now) => _moves.Value.TryGetValue(stream, out var moved) && moved.Before == before && moved.Now == now;

    /// <summary>
    /// Before the server starts: makes the event log the one of a cluster of one, or finishes what an earlier start began. When it cannot, the node goes on
    /// with the log as it was, and says so.
    /// </summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task RunAsync(CancellationToken ct)
    {
        var state = ReadState();
        if (state?.Phase == Phase.Done || (state is null && (!_factory.FoundsCluster || File.Exists(_factory.PeersPath))))
        {
            OldLogBytes = Directory.Exists(OldPath) ? SizeOf(OldPath) : null;
            return;
        }

        // Two hosts on one data folder: the second one stops here, and is started again by whoever started it.
        _factory.EnsureStoreDirectory();
        await using var claim = new FileStream(Path.Combine(_factory.StorePath, "first-node.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (!_factory.FoundsCluster)
        {
            GoBack();
            return;
        }

        using var done = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var progress = TellAsync(done.Token);
        var switched = false;
        try
        {
            if (state?.Phase != Phase.Switching)
            {
                state = await CopyAsync(ct).ConfigureAwait(false);
                if (state is null)
                {
                    return;
                }

                WriteState(state);
            }

            Switch();
            switched = true;
            _factory.WritePeers([new ClusterPeer(_settings.Node.Id, _settings.Node.Name, _factory.OwnKey(), _factory.ServerName)]);
            WriteState(state with { Phase = Phase.Done });
            _convertedNow = true;
            OldLogBytes = Directory.Exists(OldPath) ? SizeOf(OldPath) : null;
            LogDone(_logger, state.Streams.Count, OldLogBytes ?? 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !switched && Directory.Exists(_factory.JetStreamPath))
        {
            // The log of before is where it was: the node works as yesterday. The next start tries again.
            Problem = new FirstNodeProblem(null, null);
            LogFailed(_logger, ex);
        }
        finally
        {
            await done.CancelAsync().ConfigureAwait(false);
            await progress.ConfigureAwait(false);
        }

        if (Problem is not null)
        {
            File.Delete(StatePath);
            DeleteFolder(NewPath);
        }
    }

    /// <summary>
    /// A member that is alone does not begin: JetStream waits for a route to another server. A server without JetStream is enough, for a moment.
    /// </summary>
    /// <param name="usable">Completes when JetStream answers.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task completing with <paramref name="usable"/>.</returns>
    public async Task HelpToStartAsync(Task usable, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(usable);
        if (!_factory.ChecksPeers)
        {
            await usable.ConfigureAwait(false);
            return;
        }

        if (_factory.ReadPeers().Count > 1)
        {
            // The others are usually there.
            await Task.WhenAny(usable, Task.Delay(TimeSpan.FromSeconds(3), _time, ct)).ConfigureAwait(false);
            if (usable.IsCompleted)
            {
                await usable.ConfigureAwait(false);
                return;
            }
        }

        await using var helper = await StartAsync(Helper, HelperPlan(_settings.Nats.ClusterPort, null, [.. _factory.ReadPeers().Select(p => p.Key)]), ct).ConfigureAwait(false);
        await usable.ConfigureAwait(false);
    }

    /// <summary>After the server is usable: deletes the store of before at a later start than the one that replaced it, when nothing is missing.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task ForgetOldLogAsync(CancellationToken ct)
    {
        if (_convertedNow || OldLogBytes is not { } bytes || ReadState() is not { Phase: Phase.Done } state)
        {
            return;
        }

        try
        {
            await using (var server = new JetStreamApi(_factory.Endpoint()))
            {
                var present = (await server.ListAsync(ct).ConfigureAwait(false)).ToDictionary(s => s.Name, StringComparer.Ordinal);
                var missing = state.Streams.Where(s => !present.TryGetValue(s.Name, out var now) || now.LastSequence < s.LastSequence).Select(s => s.Name).ToList();
                if (missing.Count > 0)
                {
                    LogKept(_logger, OldPath, string.Join(", ", missing));
                    return;
                }
            }

            DeleteFolder(OldPath);
            OldLogBytes = null;
            LogForgotten(_logger, bytes);
        }
        catch (Exception ex) when (ex is NatsException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // The next start.
            LogNotForgotten(_logger, ex, OldPath);
        }
    }

    private static long SizeOf(string folder) => Directory.Exists(folder)
        ? new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length)
        : 0;

    private static void DeleteFolder(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    /// <summary>The copy is only worth something when it is on the disk before the old store is put aside.</summary>
    private static void Flush(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            stream.Flush(flushToDisk: true);
        }
    }

    private NatsServerPlan HelperPlan(int routeTo, string? store, IReadOnlyList<string> keys) => new(_factory.ServerName + "-helper", -1, store, NoLimit)
    {
        ClusterListen = "127.0.0.1:-1",
        Routes = [NatsProcessSpecFactory.LocalRoute(routeTo)],
        Keys = keys,
    };

    private async Task<State?> CopyAsync(CancellationToken ct)
    {
        DeleteFolder(NewPath);
        DeleteFolder(HelperPath);
        var single = Directory.Exists(_factory.JetStreamPath);
        var size = SizeOf(_factory.JetStreamPath);

        // The same log once more, and room for what the services write meanwhile.
        var (needed, free) = (size + (size / 10) + (256L * 1024 * 1024), _factory.FreeBytes());
        if (free < needed)
        {
            Problem = new FirstNodeProblem(needed, free);
            LogNoSpace(_logger, Megabytes(needed), Megabytes(free), _factory.StorePath);
            return null;
        }

        var megabytes = Megabytes(size);
        LogStarting(_logger, megabytes);
        string[] keys = [_factory.OwnKey()];
        var (newServer, newPort) = await FoundAsync(keys, ct).ConfigureAwait(false);
        await using var stopNew = newServer.ConfigureAwait(false);
        var formed = _time.GetTimestamp();
        await using var target = new JetStreamApi(_factory.TemporaryEndpoint(newPort));
        var moved = new List<Moved>();
        if (single)
        {
            var (oldServer, oldPort, _) = await StartOnFreePortsAsync(OldServer, (port, _) => new NatsServerPlan(_factory.ServerName, port, _factory.JetStreamPath, NoLimit), ct)
                .ConfigureAwait(false);
            await using var stopOld = oldServer.ConfigureAwait(false);
            await using var source = new JetStreamApi(_factory.TemporaryEndpoint(oldPort));
            await source.WaitAsync(_requestTimeout, _time, ct).ConfigureAwait(false);
            var streams = await source.ListAsync(ct).ConfigureAwait(false);
            Interlocked.Exchange(ref _total, streams.Sum(s => s.Bytes));
            foreach (var stream in streams.OrderBy(s => s.Bytes))
            {
                var remaining = _cleanup - _time.GetElapsedTime(formed);
                if (remaining > TimeSpan.Zero && stream.Bytes / SurelyCopiedPerSecond > remaining.TotalSeconds - 20)
                {
                    await Task.Delay(remaining, _time, ct).ConfigureAwait(false);
                }

                await CopyStreamAsync(source, target, stream.Name, ct).ConfigureAwait(false);
                if (await MissingConsumerAsync(source, target, stream.Name, ct).ConfigureAwait(false) is { } missing)
                {
                    // Slower than thought: once more, after that moment.
                    LogCopiedAgain(_logger, stream.Name, missing);
                    remaining = _cleanup - _time.GetElapsedTime(formed);
                    await Task.Delay(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, _time, ct).ConfigureAwait(false);
                    await target.RequestAsync("$JS.API.STREAM.DELETE." + stream.Name, [], _requestTimeout, ct).ConfigureAwait(false);
                    Interlocked.Exchange(ref _copied, 0);
                    await CopyStreamAsync(source, target, stream.Name, ct).ConfigureAwait(false);
                    if (await MissingConsumerAsync(source, target, stream.Name, ct).ConfigureAwait(false) is { } still)
                    {
                        throw new InvalidOperationException($"A consumer of the stream {stream.Name} is not where it was: {still}.");
                    }
                }

                moved.Add(await CompareAsync(source, target, stream, ct).ConfigureAwait(false));
            }
        }

        await newServer.DisposeAsync().ConfigureAwait(false);
        Flush(NewPath);
        return new State(Phase.Switching, moved);
    }

    /// <summary>The new server with a cluster of its own. Nothing is copied yet, so what went wrong, a port taken by somebody else for one, is begun again.</summary>
    private async Task<(Running Server, int Port)> FoundAsync(string[] keys, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            Running? server = null;
            try
            {
                (server, var port, var routePort) = await StartOnFreePortsAsync(NewServer, (port, routes) => new NatsServerPlan(_factory.ServerName, port, NewPath, NoLimit)
                {
                    // Not the real port: no other node may find a cluster here yet.
                    ClusterListen = string.Create(CultureInfo.InvariantCulture, $"127.0.0.1:{routes}"),
                    Routes = [NatsProcessSpecFactory.LocalRoute(routes)],
                    Keys = keys,
                }, ct).ConfigureAwait(false);
                await using var target = new JetStreamApi(_factory.TemporaryEndpoint(port));
                await FormAsync(target, port, routePort, keys, attempt * _formTimeout, ct).ConfigureAwait(false);
                return (server, port);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (server is not null)
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                }

                if (attempt == 3)
                {
                    throw;
                }

                LogFoundAgain(_logger, ex.Message);
                DeleteFolder(NewPath);
                DeleteFolder(HelperPath);
            }
        }
    }

    /// <summary>A cluster forms with two servers at least; then the second one leaves it, and one of one is a majority.</summary>
    private async Task FormAsync(JetStreamApi target, int port, int routePort, string[] keys, TimeSpan timeout, CancellationToken ct)
    {
        await using (await StartAsync(Helper, HelperPlan(routePort, HelperPath, keys), ct).ConfigureAwait(false))
        {
            await using var system = new JetStreamApi(_factory.TemporaryEndpoint(port, system: true));
            var helper = _factory.ServerName + "-helper";
            var began = _time.GetTimestamp();
            while (true)
            {
                var (leader, servers) = await system.ClusterAsync(ct).ConfigureAwait(false);
                if (leader == _factory.ServerName && servers == 1)
                {
                    break;
                }

                if (_time.GetElapsedTime(began) > timeout)
                {
                    throw new TimeoutException($"The cluster of the event log did not form: {servers} servers, led by {leader ?? "none"}.");
                }

                // A leader that removes itself takes its answer and sometimes the decision with it (measured): the lead comes first. No answer is believed;
                // what the server says next counts.
                if (leader == helper)
                {
                    await system.TryAsync("$JS.API.META.LEADER.STEPDOWN", new { placement = new { preferred = _factory.ServerName } }, ct).ConfigureAwait(false);
                }
                else if (leader is not null && servers == 2)
                {
                    await system.TryAsync("$JS.API.SERVER.REMOVE", new { peer = helper }, ct).ConfigureAwait(false);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(200), _time, ct).ConfigureAwait(false);
            }
        }

        DeleteFolder(HelperPath);
        await target.WaitAsync(timeout, _time, ct).ConfigureAwait(false);
    }

    private async Task CopyStreamAsync(JetStreamApi source, JetStreamApi target, string name, CancellationToken ct)
    {
        var inbox = source.Inbox();
        await using var chunks = await source.Connection.SubscribeCoreAsync<byte[]>(inbox, cancellationToken: ct).ConfigureAwait(false);
        await source.Connection.PingAsync(ct).ConfigureAwait(false);
        var snapshot = await source.RequestAsync("$JS.API.STREAM.SNAPSHOT." + name,
            JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["deliver_subject"] = inbox, ["chunk_size"] = ChunkBytes }), _requestTimeout, ct).ConfigureAwait(false);
        var restore = await target.RequestAsync("$JS.API.STREAM.RESTORE." + name,
            JsonSerializer.SerializeToUtf8Bytes(new { config = snapshot.GetProperty("config"), state = snapshot.GetProperty("state") }), _requestTimeout, ct).ConfigureAwait(false);
        var subject = restore.GetProperty("deliver_subject").GetString()!;
        while (true)
        {
            using var silence = CancellationTokenSource.CreateLinkedTokenSource(ct);
            silence.CancelAfter(_requestTimeout);
            NatsMsg<byte[]> chunk;
            try
            {
                chunk = await chunks.Msgs.ReadAsync(silence.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"The copy of the stream {name} stopped.");
            }

            if (chunk.Data is not { Length: > 0 } data)
            {
                if (chunk.Headers is { Code: >= 400 } headers)
                {
                    throw new InvalidOperationException($"The copy of the stream {name} was broken off: {headers.Code} {headers.MessageText}.");
                }

                break;
            }

            await target.RequestAsync(subject, data, _requestTimeout, ct).ConfigureAwait(false);
            Interlocked.Add(ref _copied, data.Length);
            if (chunk.ReplyTo is { } reply)
            {
                await source.Connection.PublishAsync(reply, cancellationToken: ct).ConfigureAwait(false);
            }
        }

        await target.RequestAsync(subject, [], _finishTimeout, ct).ConfigureAwait(false);
    }

    /// <summary>The same numbers, no new hole. Only what is too old may be gone at the front.</summary>
    private async Task<Moved> CompareAsync(JetStreamApi source, JetStreamApi target, JetStreamInfo before, CancellationToken ct)
    {
        var after = await target.InfoAsync(before.Name, ct).ConfigureAwait(false);
        var front = after.FirstSequence == before.FirstSequence
            || (after.FirstSequence > before.FirstSequence && await source.IsExpiredAsync(before, after.FirstSequence - 1, _time.GetUtcNow(), ct).ConfigureAwait(false));
        if (after.LastSequence != before.LastSequence || after.Deleted > before.Deleted || !front)
        {
            throw new InvalidOperationException($"The copy of the stream {before.Name} is not complete: {before} became {after}.");
        }

        return new Moved(before.Name, before.Created, after.Created, after.LastSequence);
    }

    /// <summary>Whether a durable consumer is not where it was; a cluster puts them in their place after it has answered that the restore is complete (measured).</summary>
    private async Task<string?> MissingConsumerAsync(JetStreamApi source, JetStreamApi target, string stream, CancellationToken ct)
    {
        var expected = await source.ConsumersAsync(stream, ct).ConfigureAwait(false);
        var began = _time.GetTimestamp();
        while (true)
        {
            var positions = await target.ConsumersAsync(stream, ct).ConfigureAwait(false);
            if (expected.FirstOrDefault(c => !positions.TryGetValue(c.Key, out var copied) || copied != c.Value).Key is not { } consumer)
            {
                return null;
            }

            if (_time.GetElapsedTime(began) > _consumerTimeout)
            {
                return $"{consumer}, {expected[consumer]} became {(positions.TryGetValue(consumer, out var wrong) ? wrong : "nothing")}";
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), _time, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The renames; what is done already is left alone.</summary>
    private void Switch()
    {
        if (!Directory.Exists(NewPath))
        {
            return;
        }

        var aside = false;
        if (Directory.Exists(_factory.JetStreamPath))
        {
            Directory.Move(_factory.JetStreamPath, OldPath);
            aside = true;
        }

        try
        {
            Directory.Move(NewPath, _factory.JetStreamPath);
        }
        catch when (aside)
        {
            Directory.Move(OldPath, _factory.JetStreamPath);
            throw;
        }
    }

    /// <summary>
    /// A start was cut off in the renames, and now the node is not to found a cluster any more: the log of before is used again. Whatever the settings say,
    /// no server starts in the middle of the renames, where it would find no log, or write into one that is replaced later. In this order: a start that is
    /// cut off here too finds what to do in the same way, because the copy goes last.
    /// </summary>
    private void GoBack()
    {
        if (_factory.ReadPeers() is [var only] && only.Id == _settings.Node.Id)
        {
            File.Delete(_factory.PeersPath);
        }

        if (!Directory.Exists(NewPath))
        {
            // Both renames were done, or there was no log before: what is in place is the copy.
            Directory.Move(_factory.JetStreamPath, NewPath);
        }

        if (!Directory.Exists(_factory.JetStreamPath) && Directory.Exists(OldPath))
        {
            Directory.Move(OldPath, _factory.JetStreamPath);
        }

        File.Delete(StatePath);
        DeleteFolder(NewPath);
        LogWentBack(_logger);
    }

    /// <summary>Until the end: how far it is, for the log and the console, and that the start needs longer, for systemd.</summary>
    private async Task TellAsync(CancellationToken ct)
    {
        var began = _time.GetTimestamp();
        try
        {
            while (true)
            {
                _systemd.Notify(new ServiceState(string.Create(CultureInfo.InvariantCulture, $"EXTEND_TIMEOUT_USEC={(long)_extension.TotalMicroseconds}")));
                await Task.Delay(_progressInterval, _time, ct).ConfigureAwait(false);
                var (copied, total) = (Interlocked.Read(ref _copied), Interlocked.Read(ref _total));
                var (percent, seconds) = (total == 0 ? 0 : Math.Min(99, 100 * copied / total), (long)_time.GetElapsedTime(began).TotalSeconds);
                var (copiedMb, totalMb) = (Megabytes(copied), Megabytes(total));
                LogProgress(_logger, percent, copiedMb, totalMb, seconds);
            }
        }
        catch (OperationCanceledException)
        {
            // Done.
        }
    }

    private async Task<Running> StartAsync(string name, NatsServerPlan plan, CancellationToken ct)
    {
        var handle = await _supervisor.StartAsync(_factory.CreateTemporary(name, plan), ct).ConfigureAwait(false);
        var running = new Running(handle, Path.Combine(_factory.StorePath, name + ".conf"));
        if (handle.State == SupervisedProcessState.Running)
        {
            return running;
        }

        var reason = handle.LastExitReason ?? handle.State.ToString();
        await running.DisposeAsync().ConfigureAwait(false);
        throw new SupervisorException(HostErrors.ProcessFailed(name), $"The server {name} did not start: {reason}.");
    }

    /// <summary>A port that is free now can be taken before the server has it.</summary>
    private async Task<(Running Server, int Port, int RoutePort)> StartOnFreePortsAsync(string name, Func<int, int, NatsServerPlan> plan, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var (port, routePort) = (FreePort(), FreePort());
            try
            {
                return (await StartAsync(name, plan(port, routePort), ct).ConfigureAwait(false), port, routePort);
            }
            catch (SupervisorException) when (attempt < 5)
            {
                // Another one.
            }
        }
    }

    private State? ReadState()
    {
        try
        {
            return File.Exists(StatePath) ? JsonSerializer.Deserialize<State>(File.ReadAllBytes(StatePath), JsonSerializerOptions.Web) : null;
        }
        catch (JsonException)
        {
            // Written in one piece; a damaged one says nothing. The store that is there is used.
            return null;
        }
    }

    private void WriteState(State state) => NatsProcessSpecFactory.WriteOwnerOnly(StatePath, JsonSerializer.Serialize(state, JsonSerializerOptions.Web));

    private static long Megabytes(long bytes) => (bytes + (1 << 20) - 1) >> 20;

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    [LoggerMessage(EventId = 1162, Level = LogLevel.Information,
        Message = "This node becomes the first one of a cluster: its event log ({Megabytes} MB) is copied once, the start takes longer. Do not stop it; a start that is cut off begins again")]
    private static partial void LogStarting(ILogger logger, long megabytes);

    [LoggerMessage(EventId = 1163, Level = LogLevel.Information, Message = "Copying the event log for the cluster: {Percent} % ({Copied} of {Total} MB, {Seconds} s)")]
    private static partial void LogProgress(ILogger logger, long percent, long copied, long total, long seconds);

    [LoggerMessage(EventId = 1164, Level = LogLevel.Information,
        Message = "The event log is the one of a cluster now ({Streams} streams). The log of before ({Bytes} bytes) is kept until a later start has found the new one complete")]
    private static partial void LogDone(ILogger logger, int streams, long bytes);

    [LoggerMessage(EventId = 1165, Level = LogLevel.Error,
        Message = "The event log cannot be copied for the cluster: {Needed} MB of free disk space are needed in {Folder}, {Free} MB are free. The node goes on alone; free some space and start it again")]
    private static partial void LogNoSpace(ILogger logger, long needed, long free, string folder);

    [LoggerMessage(EventId = 1166, Level = LogLevel.Error, Message = "The event log could not be copied for the cluster. Nothing is lost: the node goes on alone, and the next start tries again")]
    private static partial void LogFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1167, Level = LogLevel.Error, Message = "The event log of before the cluster stays in {Folder}: the new one lacks records of {Streams}")]
    private static partial void LogKept(ILogger logger, string folder, string streams);

    [LoggerMessage(EventId = 1168, Level = LogLevel.Information, Message = "The event log of before the cluster is deleted ({Bytes} bytes)")]
    private static partial void LogForgotten(ILogger logger, long bytes);

    [LoggerMessage(EventId = 1169, Level = LogLevel.Warning, Message = "The event log of before the cluster could not be deleted yet: {Folder}")]
    private static partial void LogNotForgotten(ILogger logger, Exception exception, string folder);

    [LoggerMessage(EventId = 1172, Level = LogLevel.Warning, Message = "The cluster of one did not form, tried again: {Reason}")]
    private static partial void LogFoundAgain(ILogger logger, string reason);

    [LoggerMessage(EventId = 1173, Level = LogLevel.Warning, Message = "The stream {Stream} is copied once more: a consumer is missing ({Consumer})")]
    private static partial void LogCopiedAgain(ILogger logger, string stream, string consumer);

    [LoggerMessage(EventId = 1174, Level = LogLevel.Warning,
        Message = "A start was cut off while the event log was made ready for a cluster, and this node does not found one any more: it goes on with the log of before")]
    private static partial void LogWentBack(ILogger logger);

    private enum Phase
    {
        Switching,
        Done,
    }

    private sealed record State(Phase Phase, IReadOnlyList<Moved> Streams);

    /// <summary>A copied stream: its creation time (ticks) before and now, and its last record.</summary>
    private sealed record Moved(string Name, long Before, long Now, long LastSequence);

    /// <summary>A server that is stopped at the end of its use.</summary>
    private sealed class Running(ISupervisedProcessHandle handle, string config) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await handle.StopAsync(CancellationToken.None).ConfigureAwait(false);
            File.Delete(config);
        }
    }
}
