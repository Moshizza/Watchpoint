using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Watchpoint.IntegrationHost.Context;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Integrations.Loading;
using Watchpoint.Kernel.Protobuf;

namespace Watchpoint.IntegrationHost;

/// <summary>
/// The host's side of a host link session (IHO §5): sends Hello, runs the node's requests against the connector instances,
/// streams their observations, health, logs and metrics, and asks the node for store and secret values.
/// </summary>
internal sealed partial class HostSession : IAsyncDisposable
{
    // What a connector that honours the stop's cancellation has, past it, to be disposed.
    private static readonly TimeSpan _stopMargin = TimeSpan.FromSeconds(2);

    // How long a restarting host gives its last messages to reach the node.
    private static readonly TimeSpan _flushBudget = TimeSpan.FromSeconds(5);

    private readonly HostOptions _options;
    private readonly ILogger _logger;
    private readonly Channel<HostToNode> _outgoing = Channel.CreateUnbounded<HostToNode>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<string, HostedInstance> _instances = new(StringComparer.Ordinal);
    // Instances removed and not yet known to have ended (T4.01g): an ended one leaves, a stuck one stays as long as the process.
    private readonly ConcurrentDictionary<HostedInstance, bool> _ending = new();
    private readonly string _processStartId = Guid.NewGuid().ToString("N");
    private volatile bool _restarting;
    private ITimer? _watchdog;
    private TaskCompletionSource? _linkEnded;
    private readonly ConcurrentDictionary<ulong, CancellationTokenSource> _requests = new();
    private readonly ConcurrentDictionary<ulong, (ContextRequest Request, TaskCompletionSource<ContextReply> Reply)> _contextCalls = new();
    private readonly CancellationTokenSource _closed = new();
    private long _contextIds;
    private ulong _seq;
    private volatile bool _shutdown;
    private readonly ConcurrentDictionary<string, ConnectionWrites> _writes = new(StringComparer.Ordinal);
    // Cancelled while there is no link to a node.
    private volatile CancellationTokenSource _linkUp = NoLink();
    private string? _resumeToken;
    private string? _refusedInstance;
    private ulong _lastNodeSeq;
    private UdpDispatcher? _udp;
    private TaskCompletionSource<CertificateIssued>? _renewal;

    /// <summary>Creates a session.</summary>
    /// <param name="options">How the host was started.</param>
    /// <param name="time">The clock.</param>
    /// <param name="loggers">The loggers.</param>
    /// <param name="buffer">A remote host's durable observation buffer (IHO §10), or <see langword="null"/>.</param>
    public HostSession(HostOptions options, TimeProvider time, ILoggerFactory loggers, Remote.ObservationBuffer? buffer = null)
    {
        _options = options;
        Time = time;
        Loggers = loggers;
        Buffer = buffer;
        _logger = loggers.CreateLogger("Watchpoint.IntegrationHost");
        Observations = new ObservationBatcher(Send, options.MaxBatchItems, options.MaxBufferedObservations, buffer is null ? null : new ObservationDurability(
            buffer,
            ConnectionOf,
            connection => _instances.Values.FirstOrDefault(i => string.Equals(i.ConnectionId, connection, StringComparison.Ordinal))?.Id,
            () => [.. _instances.Values.Select(i => i.ConnectionId).OfType<string>()],
            instance => RefusedAsOver(instance, "a report")), time, serves: _instances.ContainsKey, maxBytes: options.MaxBufferedBytes);
        Logs = new LogShipper(Send, options.LogEventsPerSecond, time);
    }

    /// <summary>
    /// The connection a report belongs to: of a running instance, or of one the host is stopping (what it reports as it stops
    /// is kept). Null once it was asked to end or did not stop: an abandoned instance records nothing.
    /// </summary>
    internal string? ConnectionOf(string instance) =>
        _instances.TryGetValue(instance, out var hosted) ? hosted.ConnectionId
            : _ending.Keys.FirstOrDefault(i => i.Leaving && !i.Stuck && string.Equals(i.Id, instance, StringComparison.Ordinal))?.ConnectionId;

    /// <summary>Gets a remote host's durable observation buffer.</summary>
    public Remote.ObservationBuffer? Buffer { get; }

    /// <summary>Gets the pauses between links (default: <see cref="HostOptions.ReconnectDelay"/>).</summary>
    public IReconnectSchedule? Schedule { get; init; }

    /// <summary>Gets what runs when the node welcomes the host (remote hosts: site package keys, buffer limits, renewal check).</summary>
    public Action<Welcome>? Welcomed { get; init; }

    /// <summary>Gets where an instance's package folder comes from (remote hosts: their cache, fetched from the node); default <c>Initialize.package_dir</c>.</summary>
    public Func<Initialize, CancellationToken, Task<string>>? ResolvePackage { get; init; }

    public TimeProvider Time { get; }

    /// <summary>Gets how far the node's clock is ahead of this machine's (at the last welcome): times the node sends are in its clock.</summary>
    public TimeSpan NodeClockOffset { get; private set; }

    public ILoggerFactory Loggers { get; }

    public ObservationBatcher Observations { get; }

    public LogShipper Logs { get; }

    public PackageContexts Packages { get; } = new();

    /// <summary>Gets the inbound UDP sockets of the host's instances (one per bind address and port; shared by share key).</summary>
    public UdpDispatcher Udp => _udp ??= new UdpDispatcher(Loggers.CreateLogger<UdpDispatcher>());

    /// <summary>Gets a factory that replaces package loading (tests run connectors of the test process through the full link).</summary>
    public Func<Initialize, Integration.Abstractions.IConnector?>? ConnectorFactory { get; init; }

    /// <summary>
    /// Gets what ends the process when it does not end by itself within <see cref="HostOptions.RestartDeadline"/> after the
    /// node asked for a restart (a connector's own thread, a stop that never returns).
    /// </summary>
    public Action? ForceExit { get; init; }

    /// <summary>Gets whether the host has a session with a node now.</summary>
    public bool IsLinkUp => !_linkUp.IsCancellationRequested;

    /// <summary>Gets a token that is cancelled when the link to the node drops, and while there is none.</summary>
    public CancellationToken LinkDown => _linkUp.Token;

    /// <summary>Gets the instances currently loaded (tests).</summary>
    public int InstanceCount => _instances.Count;

    /// <summary>Runs the session on one link (no reconnection) until the node shuts the host down or the link is lost.</summary>
    /// <param name="reader">Messages from the node.</param>
    /// <param name="writer">Messages to the node.</param>
    /// <param name="ct">Stops the session (the process is stopping).</param>
    /// <returns>The exit code (<see cref="HostExitCodes"/>).</returns>
    public Task<int> RunAsync(IAsyncStreamReader<NodeToHost> reader, IAsyncStreamWriter<HostToNode> writer, CancellationToken ct)
    {
        var calls = new Queue<HostLinkCall>([new HostLinkCall(reader, writer)]);
        return RunAsync(_ => calls.TryDequeue(out var call) ? call : throw new IOException("This link cannot be opened again."), ct);
    }

    /// <summary>
    /// Runs the session until the node shuts the host down, refuses it, or its link stays lost: a link that drops is opened again
    /// every <see cref="HostOptions.ReconnectDelay"/> and the session resumed (IHO §5.4) — instances keep running meanwhile —
    /// for at most <see cref="HostOptions.ResumeWindow"/>.
    /// </summary>
    /// <param name="connect">Opens a link to the node.</param>
    /// <param name="ct">Stops the session (the process is stopping).</param>
    /// <returns>The exit code (<see cref="HostExitCodes"/>).</returns>
    public async Task<int> RunAsync(Func<CancellationToken, HostLinkCall> connect, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connect);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct, _closed.Token);
        var exit = HostExitCodes.LinkLost;
        try
        {
            var welcomed = false;
            var lostAt = 0L;
            while (true)
            {
                var end = await RunLinkAsync(connect, welcomed, stopping.Token).ConfigureAwait(false);
                if (end == LinkEnd.Shutdown || (end == LinkEnd.Refused && !_options.Remote) || stopping.IsCancellationRequested)
                {
                    exit = _restarting ? HostExitCodes.Restart
                        : end == LinkEnd.Refused ? HostExitCodes.Refused
                        : end == LinkEnd.Shutdown || _shutdown || ct.IsCancellationRequested ? HostExitCodes.Shutdown : HostExitCodes.LinkLost;
                    break;
                }

                if (end == LinkEnd.Lost)
                {
                    welcomed = true;
                    lostAt = Time.GetTimestamp();
                    if (_resumeToken is null && !_options.Remote)
                    {
                        break;
                    }
                }
                else if (!_options.Remote && (end == LinkEnd.Refused || !welcomed || Time.GetElapsedTime(lostAt) >= _options.ResumeWindow))
                {
                    // An isolated host lives only as long as its node; a remote host keeps trying (it runs on its own, IHO §10).
                    break;
                }

                var delay = Schedule?.Next(end) ?? _options.ReconnectDelay;
                if (delay > TimeSpan.Zero)
                {
                    LogReconnecting(_logger, delay);
                    await Task.Delay(delay, Time, stopping.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            exit = _restarting ? HostExitCodes.Restart : _shutdown || ct.IsCancellationRequested ? HostExitCodes.Shutdown : HostExitCodes.LinkLost;
        }
        finally
        {
            await StopAllAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            FailContextCalls("The link to the node is closed.");
            Observations.Close();
            _outgoing.Writer.TryComplete();
            LogEnded(_logger, exit);
        }

        return exit;
    }

    private async Task<LinkEnd> RunLinkAsync(Func<CancellationToken, HostLinkCall> connect, bool resuming, CancellationToken ct)
    {
        HostLinkCall call;
        try
        {
            call = connect(ct);
        }
        catch (Exception ex) when (ex is IOException or RpcException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            return LinkEnd.NotConnected;
        }

        using var owner = call.Owner;
        using var link = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? writing = null, status = null;
        var welcomed = false;
        var ended = _linkEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await call.Writer.WriteAsync(new HostToNode { Hello = Hello(resuming) }, link.Token).ConfigureAwait(false);
            if (!await call.Reader.MoveNext(link.Token).ConfigureAwait(false))
            {
                return LinkEnd.NotConnected;
            }

            if (call.Reader.Current.BodyCase != NodeToHost.BodyOneofCase.Welcome || !call.Reader.Current.Welcome.Accepted)
            {
                LogRefused(_logger, call.Reader.Current.Welcome?.Refusal?.Code ?? call.Reader.Current.BodyCase.ToString());
                return LinkEnd.Refused;
            }

            welcomed = true;
            var welcome = call.Reader.Current.Welcome;
            NodeClockOffset = welcome.NodeTimeUs > 0 ? WpValueProto.FromMicroseconds(welcome.NodeTimeUs) - Time.GetUtcNow() : TimeSpan.Zero;
            _resumeToken = welcome.ResumeToken.Length > 0 ? welcome.ResumeToken : null;
            if (welcome.Limits is { } limits)
            {
                Observations.MaxBatchItems = limits.MaxBatchItems > 0 ? (int)limits.MaxBatchItems : Observations.MaxBatchItems;
                Logs.EventsPerSecond = limits.LogEventsPerSecond > 0 ? (int)limits.LogEventsPerSecond : Logs.EventsPerSecond;
            }

            LogWelcomed(_logger, welcome.SessionId, welcome.Protocol, welcome.Resumed);
            Schedule?.Welcomed();
            if (Buffer is not null && welcome.Limits is { BufferMaxBytes: > 0, BufferMaxAgeSeconds: > 0 } bufferLimits)
            {
                Buffer.Limits = new Remote.BufferLimits((long)Math.Min(bufferLimits.BufferMaxBytes, long.MaxValue), TimeSpan.FromSeconds(bufferLimits.BufferMaxAgeSeconds));
            }

            Welcomed?.Invoke(welcome);
            if (resuming && !welcome.Resumed)
            {
                // A new session: the node starts its connections again from scratch.
                await StopAllAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                Observations.Reset();
                FailContextCalls("The node started a new session.");
                _lastNodeSeq = 0;
            }

            writing = WriteLoopAsync(call.Writer, link);
            if (welcome.Resumed)
            {
                // What may have been lost on the old link: the batch in flight, the context requests not answered.
                Observations.Resend();
                foreach (var (request, _) in _contextCalls.Values)
                {
                    Send(new HostToNode { Context = request });
                }
            }

            // Durable buffer: send again from it.
            Observations.SetOnline(true);
            Buffer?.LinkUp();
            _linkUp = new CancellationTokenSource();
            PushStoreWrites();

            status = StatusLoopAsync(TimeSpan.FromSeconds(welcome.Limits?.StatusIntervalSeconds is > 0 and var s ? s : 10), link.Token);
            while (await call.Reader.MoveNext(link.Token).ConfigureAwait(false))
            {
                if (call.Reader.Current.Seq > 0)
                {
                    _lastNodeSeq = call.Reader.Current.Seq;
                }

                Dispatch(call.Reader.Current);
            }

            return _shutdown ? LinkEnd.Shutdown : LinkEnd.Lost;
        }
        catch (Exception ex) when (ex is OperationCanceledException or RpcException or IOException or InvalidOperationException)
        {
            return _shutdown || ct.IsCancellationRequested ? LinkEnd.Shutdown : welcomed ? LinkEnd.Lost : LinkEnd.NotConnected;
        }
        finally
        {
            Observations.SetOnline(false);
            await _linkUp.CancelAsync().ConfigureAwait(false);
            _renewal?.TrySetException(new IOException("The link to the node dropped."));
            await link.CancelAsync().ConfigureAwait(false);
            await Quietly(writing).ConfigureAwait(false);
            await Quietly(status).ConfigureAwait(false);
            ended.TrySetResult();
        }
    }

    private static CancellationTokenSource NoLink()
    {
        var none = new CancellationTokenSource();
        none.Cancel();
        return none;
    }

    private Hello Hello(bool resuming) => new()
    {
        HostId = _options.HostId,
        MinProtocol = HostOptions.MinProtocol,
        MaxProtocol = HostOptions.MaxProtocol,
        Kind = _options.Remote ? HostKind.Remote : HostKind.Isolated,
        HostVersion = typeof(HostSession).Assembly.GetName().Version?.ToString() ?? "0.0.0",
        Os = RuntimeInformation.OSDescription,
        Arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
        ProcessId = Environment.ProcessId,
        SessionToken = resuming ? string.Empty : _options.SessionToken,
        ResumeToken = resuming ? _resumeToken ?? string.Empty : string.Empty,
        LastNodeSeq = resuming ? _lastNodeSeq : 0,
        EndsInstances = true,
        ProcessStartId = _processStartId,
    };

    private void FailContextCalls(string reason)
    {
        foreach (var (id, (_, reply)) in _contextCalls)
        {
            reply.TrySetException(new OperationCanceledException(reason));
            _contextCalls.TryRemove(id, out _);
        }
    }

    private static async Task Quietly(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or RpcException or IOException or InvalidOperationException)
        {
            // The link is gone.
        }
    }

    /// <summary>Queues a message to the node.</summary>
    /// <param name="message">The message (its seq is set when written).</param>
    public void Send(HostToNode message) => _outgoing.Writer.TryWrite(message);

    /// <summary>Asks the node for a context service (store, secret) and waits for its reply.</summary>
    /// <param name="request">The request (its id is set here).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The reply.</returns>
    public async Task<ContextReply> CallContextAsync(ContextRequest request, CancellationToken ct)
    {
        var id = (ulong)Interlocked.Increment(ref _contextIds);
        request.Id = id;
        var reply = new TaskCompletionSource<ContextReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _contextCalls[id] = (request, reply);
        try
        {
            using var registration = ct.Register(() => reply.TrySetCanceled(ct));
            Send(new HostToNode { Context = request });
            return await reply.Task.ConfigureAwait(false);
        }
        finally
        {
            _contextCalls.TryRemove(id, out _);
        }
    }

    /// <summary>Observations were confirmed, or there is a node again: store writes kept meanwhile can go.</summary>
    private void PushStoreWrites()
    {
        if (Buffer is { HasStoreWrites: true })
        {
            foreach (var instance in _instances.Values)
            {
                _ = instance.PushStoreWritesAsync();
            }
        }
    }

    /// <summary>What the instances of a connection share to write to its store.</summary>
    internal ConnectionWrites WritesOf(string connection) => _writes.GetOrAdd(connection, _ => new ConnectionWrites());

    /// <summary>A store write kept while there was no node was not taken by the next one.</summary>
    internal void StoreWriteDropped(string connection, string key, string code) => LogStoreWriteDropped(_logger, connection, key, code);

    /// <summary>
    /// Something of an instance that is over is not taken. That is meant for one the node has given up; of any other it means an event that
    /// is lost, or that the next instance reads again. Said once for each instance: one that was given up may go on for long.
    /// </summary>
    internal void RefusedAsOver(string instance, string what)
    {
        if (string.Equals(Interlocked.Exchange(ref _refusedInstance, instance), instance, StringComparison.Ordinal))
        {
            return;
        }

        var ending = _ending.Keys.FirstOrDefault(i => string.Equals(i.Id, instance, StringComparison.Ordinal));
        var state = _instances.ContainsKey(instance) ? "replaced" : ending is null ? "ended" : ending.Stuck ? "stuck" : ending.Leaving ? "leaving" : "given up";
        LogRefusedAsOver(_logger, what, instance, ending?.ConnectionId, state);
    }

    /// <summary>Asks the node for a renewed certificate (remote hosts, IHO §8 step 5); one request at a time.</summary>
    /// <param name="csrPem">The request for the new key.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The node's answer: the certificate, or why it refused.</returns>
    public async Task<CertificateIssued> RenewCertificateAsync(string csrPem, CancellationToken ct)
    {
        var answer = new TaskCompletionSource<CertificateIssued>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _renewal, answer, null) is not null)
        {
            throw new InvalidOperationException("A renewal is already in progress.");
        }

        try
        {
            Send(new HostToNode { RenewCertificate = new RenewCertificate { CsrPem = csrPem } });
            return await answer.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.CompareExchange(ref _renewal, null, answer);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAllAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        await _closed.CancelAsync().ConfigureAwait(false);
        _closed.Dispose();
        Observations.Dispose();
    }

    /// <summary>Writes the queue on one link; a write that fails ends the link (the session may resume on the next).</summary>
    private async Task WriteLoopAsync(IAsyncStreamWriter<HostToNode> writer, CancellationTokenSource link)
    {
        try
        {
            await foreach (var message in _outgoing.Reader.ReadAllAsync(link.Token).ConfigureAwait(false))
            {
                if (message.BodyCase == HostToNode.BodyOneofCase.Context && !_contextCalls.ContainsKey(message.Context.Id))
                {
                    // Nobody waits for it any more (the link dropped before it left): a later write must not be undone by it.
                    continue;
                }

                message.Seq = ++_seq;
                await writer.WriteAsync(message, link.Token).ConfigureAwait(false);
            }

            if (writer is IClientStreamWriter<HostToNode> client)
            {
                await client.CompleteAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is RpcException or IOException or InvalidOperationException)
        {
            await link.CancelAsync().ConfigureAwait(false);
        }
    }

    private async Task StatusLoopAsync(TimeSpan interval, CancellationToken ct)
    {
        using var process = Process.GetCurrentProcess();
        var lastCpu = process.TotalProcessorTime;
        var lastAt = Time.GetTimestamp();
        using var timer = new PeriodicTimer(interval, Time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                process.Refresh();
                var cpu = process.TotalProcessorTime;
                var elapsed = Time.GetElapsedTime(lastAt);
                var percent = elapsed > TimeSpan.Zero ? (cpu - lastCpu).TotalMilliseconds / elapsed.TotalMilliseconds / Environment.ProcessorCount * 100 : 0;
                (lastCpu, lastAt) = (cpu, Time.GetTimestamp());
                Send(new HostToNode
                {
                    Status = new HostStatus
                    {
                        CpuPercent = percent,
                        WorkingSetBytes = process.WorkingSet64,
                        ManagedBytes = GC.GetTotalMemory(false),
                        Connections = (uint)_instances.Count,
                        Threads = (uint)process.Threads.Count,
                        BufferedObservations = (ulong)Observations.Buffered,
                        BufferBytes = (ulong)Math.Max(0, Buffer?.Bytes ?? 0),
                        BufferDropped = (ulong)Math.Max(0, Buffer?.TakeDropped() ?? 0),
                    },
                });
            }
        }
        catch (OperationCanceledException)
        {
            // Session over.
        }
    }

    private void Dispatch(NodeToHost message)
    {
        switch (message.BodyCase)
        {
            case NodeToHost.BodyOneofCase.Request when message.Request.KindCase == Request.KindOneofCase.Cancel:
                if (_requests.TryGetValue(message.Request.Cancel, out var cancel))
                {
                    cancel.Cancel();
                }

                break;
            case NodeToHost.BodyOneofCase.Request:
                _ = HandleRequestAsync(message.Request);
                break;
            case NodeToHost.BodyOneofCase.ContextReply:
                if (_contextCalls.TryRemove(message.ContextReply.Id, out var call))
                {
                    call.Reply.TrySetResult(message.ContextReply);
                }

                break;
            case NodeToHost.BodyOneofCase.Ack:
                Observations.OnAck(message.Ack);
                PushStoreWrites();
                break;
            case NodeToHost.BodyOneofCase.Settled:
                Observations.OnSettled(message.Settled);
                PushStoreWrites();
                break;
            case NodeToHost.BodyOneofCase.DeviceMap:
                if (_instances.TryGetValue(message.DeviceMap.InstanceId, out var instance))
                {
                    instance.Map.Apply(message.DeviceMap);
                }

                break;
            case NodeToHost.BodyOneofCase.ProtocolTrace:
                if (_instances.TryGetValue(message.ProtocolTrace.InstanceId, out var traced))
                {
                    traced.SetProtocolTrace(message.ProtocolTrace.UntilUs);
                }

                break;
            case NodeToHost.BodyOneofCase.Shutdown:
                _ = ShutdownAsync(message.Shutdown);
                break;
            case NodeToHost.BodyOneofCase.Inbound:
                _ = AnswerInboundAsync(message.Inbound);
                break;
            case NodeToHost.BodyOneofCase.Certificate:
                _renewal?.TrySetResult(message.Certificate);
                break;
            default:
                LogIgnored(_logger, message.BodyCase.ToString());
                break;
        }
    }

    private async Task AnswerInboundAsync(InboundCall call)
    {
        var reply = _instances.TryGetValue(call.InstanceId, out var instance)
            ? await instance.HandleInboundAsync(call, _closed.Token).ConfigureAwait(false)
            : new InboundReply { Id = call.Id, StatusCode = 404 };
        Send(new HostToNode { InboundReply = reply });
    }

    private async Task ShutdownAsync(Shutdown shutdown)
    {
        LogShutdown(_logger, shutdown.Reason);
        _shutdown = true;
        await StopAllAsync(TimeSpan.FromSeconds(shutdown.GraceSeconds is > 0 and var grace ? grace : 15)).ConfigureAwait(false);
        await _closed.CancelAsync().ConfigureAwait(false);
    }

    private async Task HandleRequestAsync(Request request)
    {
        using var cancel = new CancellationTokenSource();
        _requests[request.Id] = cancel;
        Reply reply;
        try
        {
            reply = await ExecuteAsync(request, cancel.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            reply = Faults.Of(Faults.Cancelled, "The request was cancelled.", Integration.Abstractions.Model.FailureCategory.Timeout);
        }
        catch (Remote.HostFaultException ex)
        {
            reply = Faults.Of(ex.Code, ex.Message, ex.Failure);
        }
        catch (OutOfMemoryException ex)
        {
            // Over its memory limit (IHO §6.3): the host cannot be trusted to go on; it ends and the node restarts it.
            Environment.FailFast("Host out of memory (System.OutOfMemoryException).", ex);
            throw;
        }
        catch (Exception ex)
        {
            var detail = _instances.TryGetValue(request.InstanceId, out var faulted) ? faulted.Mask(ex) : ex.GetType().FullName + ": " + ex.Message;
            reply = Faults.Of(Faults.ConnectorFault, detail, Integration.Abstractions.Model.FailureCategory.InternalError);
            reply.Fault.ExceptionType = ex.GetType().Name;
        }
        finally
        {
            _requests.TryRemove(request.Id, out _);
        }

        // What the connector reported during the call reaches the node before the reply, as in-process (IHO §5.2).
        try
        {
            await Observations.WaitAcknowledgedAsync(_closed.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // The link is closing: the reply is lost with it.
        }

        reply.RequestId = request.Id;
        Send(new HostToNode { Reply = reply });
        if (reply.Ended?.Outcome == EndInstanceReply.Types.Outcome.Restarting)
        {
            _ = RestartAsync(request.InstanceId);
        }
    }

    /// <summary>
    /// Ends an instance that does not end by itself (T4.01g): gone once it is disposed and every call of it returned. Else
    /// this process ends, when the node allows it and it is certainly started again; else the node is told it still runs.
    /// </summary>
    private async Task<EndInstanceReply> EndAsync(string instanceId, bool allowRestart)
    {
        var instances = _ending.Keys.Where(i => string.Equals(i.Id, instanceId, StringComparison.Ordinal)).ToList();
        if (_instances.TryRemove(instanceId, out var current))
        {
            // Not as leaving: the node has given it up, and what it reports from now on is not wanted.
            Observations.Forget(instanceId);
            Retire(current);
            instances.Add(current);
        }

        var ended = await Task.WhenAll(instances.Select(EndedWithinAsync)).ConfigureAwait(false);
        var outcome = ended.All(e => e) ? EndInstanceReply.Types.Outcome.Gone
            : allowRestart && _options.RestartedByService ? EndInstanceReply.Types.Outcome.Restarting
            : EndInstanceReply.Types.Outcome.StillRunning;
        if (outcome != EndInstanceReply.Types.Outcome.Gone)
        {
            LogNotEnded(_logger, instanceId, _options.EndBudget, outcome == EndInstanceReply.Types.Outcome.Restarting);
        }

        return new EndInstanceReply { Outcome = outcome };
    }

    /// <summary>Waits for a stop and dispose, not for calls still out: one that has not ended after it may go on running.</summary>
    private async Task LeaveAsync(HostedInstance instance, Task stopping, TimeSpan budget)
    {
        try
        {
            await stopping.WaitAsync(budget, Time).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Too slow, or a dispose that threw.
        }

        instance.Stuck = !instance.Ended.IsCompleted;
        instance.Leaving = false;
    }

    private void Retire(HostedInstance instance)
    {
        _ending[instance] = true;
        _ = instance.Ended.ContinueWith(_ => _ending.TryRemove(instance, out bool _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Whether a retired instance is disposed and every call of it returned within the budget; when not, it is stuck.</summary>
    private async Task<bool> EndedWithinAsync(HostedInstance instance)
    {
        try
        {
            await Task.WhenAll(instance.DisposeAsync().AsTask(), instance.Ended).WaitAsync(_options.EndBudget, Time).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Too slow, or a dispose that threw: Ended says whether it has returned.
        }

        instance.Stuck = !instance.Ended.IsCompleted;
        return !instance.Stuck;
    }

    /// <summary>Ends the process so that the service manager starts a new one: the other connections stop as at a shutdown.</summary>
    private async Task RestartAsync(string instanceId)
    {
        if (_restarting)
        {
            return;
        }

        _restarting = true;
        _shutdown = true;
        LogRestarting(_logger, instanceId);
        // Held: it ends the process should this not, or a connector's thread keep it alive.
        _watchdog = Time.CreateTimer(_ => ForceExit?.Invoke(), null, _options.RestartDeadline, Timeout.InfiniteTimeSpan);
        await StopAllAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        Observations.Persist();

        // The node must have the answer: what is queued is written and the request stream completed, then the node ends the
        // call once it has read it all. A link that does not do that in time is closed anyway.
        var link = _linkEnded?.Task ?? Task.CompletedTask;
        _outgoing.Writer.TryComplete();
        try
        {
            await link.WaitAsync(_flushBudget, Time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Closed below.
        }

        try
        {
            await _closed.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The session ended by itself.
        }
    }

    private async Task<Reply> ExecuteAsync(Request request, CancellationToken ct)
    {
        if (request.KindCase == Request.KindOneofCase.EndInstance)
        {
            return new Reply { Ended = await EndAsync(request.InstanceId, request.EndInstance.AllowHostRestart).ConfigureAwait(false) };
        }

        if (request.KindCase == Request.KindOneofCase.Initialize)
        {
            if (_restarting)
            {
                return Faults.Of(Faults.Restarting, "The host is restarting.", Integration.Abstractions.Model.FailureCategory.ConnectionDown);
            }

            var connection = request.Initialize.Info.Id;
            if (request.Initialize is { NodeEndsInstances: true, BesidePredecessor: false }
                && _ending.Keys.FirstOrDefault(i => i.Stuck && string.Equals(i.ConnectionId, connection, StringComparison.Ordinal)) is { } stuck)
            {
                // The node decides what becomes of it before this one starts.
                return new Reply { Initialized = new InitializeReply { PredecessorInstanceId = stuck.Id } };
            }

            var created = new HostedInstance(request.InstanceId, this);
            if (!_instances.TryAdd(request.InstanceId, created))
            {
                return Faults.Of(Faults.InstanceExists, request.InstanceId, Integration.Abstractions.Model.FailureCategory.InvalidState);
            }

            try
            {
                var initialized = await created.InitializeAsync(request.Initialize, ct).ConfigureAwait(false);
                if (Buffer is not null)
                {
                    Observations.Serve();
                    PushStoreWrites();
                }

                return new Reply { Initialized = initialized };
            }
            catch
            {
                _instances.TryRemove(request.InstanceId, out _);
                Observations.Forget(request.InstanceId);
                await created.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        if (!_instances.TryGetValue(request.InstanceId, out var instance))
        {
            return Faults.Of(Faults.InstanceNotFound, request.InstanceId, Integration.Abstractions.Model.FailureCategory.InvalidState);
        }

        if (request.KindCase == Request.KindOneofCase.Dispose)
        {
            // Not as leaving: the node asked for the stop before, and after it a connector reports nothing (INT L6).
            _instances.TryRemove(request.InstanceId, out _);
            Observations.Forget(request.InstanceId);
            Retire(instance);
            await instance.DisposeAsync().ConfigureAwait(false);
            return new Reply { Ok = new Empty() };
        }

        return await instance.ExecuteAsync(request, ct).ConfigureAwait(false);
    }

    private async Task StopAllAsync(TimeSpan grace)
    {
        // All of them are known as leaving before one is taken out: what they report until they have stopped is kept, and so is the cursor
        // of what they reported (ConnectionOf). Else an event is lost, or the next instance reads it again and it gets a second id.
        var instances = _instances.Values.ToList();
        foreach (var instance in instances)
        {
            instance.Leaving = true;
            Retire(instance);
        }

        _instances.Clear();
        using var timeout = new CancellationTokenSource(grace);

        // Bounded: a connector that ignores the token is left behind (and remembered), the others and the session go on.
        await Task.WhenAll(instances.Select(i => LeaveAsync(i, i.StopAndDisposeAsync(timeout.Token), grace + _stopMargin))).ConfigureAwait(false);
    }

    [LoggerMessage(1, LogLevel.Error, "The node refused the session: {Reason}")]
    private static partial void LogRefused(ILogger logger, string reason);

    [LoggerMessage(2, LogLevel.Information, "Session {SessionId} open, protocol {Protocol}, resumed {Resumed}")]
    private static partial void LogWelcomed(ILogger logger, string sessionId, uint protocol, bool resumed);

    [LoggerMessage(6, LogLevel.Warning, "Link to the node lost; reconnecting in {Delay}")]
    private static partial void LogReconnecting(ILogger logger, TimeSpan delay);

    [LoggerMessage(3, LogLevel.Information, "Session ended, exit code {ExitCode}")]
    private static partial void LogEnded(ILogger logger, int exitCode);

    [LoggerMessage(7, LogLevel.Warning, "Instance {InstanceId} did not end within {Budget}; the host restarts: {Restarts}")]
    private static partial void LogNotEnded(ILogger logger, string instanceId, TimeSpan budget, bool restarts);

    [LoggerMessage(8, LogLevel.Warning, "Restarting the host to end instance {InstanceId}")]
    private static partial void LogRestarting(ILogger logger, string instanceId);

    [LoggerMessage(9, LogLevel.Information, "Connection {ConnectionId}: the store write of {Key} made while there was no node is not used ({Reason})")]
    private static partial void LogStoreWriteDropped(ILogger logger, string connectionId, string key, string reason);

    [LoggerMessage(10, LogLevel.Information, "Not taken, {What}: instance {InstanceId} of connection {ConnectionId} is over ({State})")]
    private static partial void LogRefusedAsOver(ILogger logger, string what, string instanceId, string? connectionId, string state);

    [LoggerMessage(4, LogLevel.Information, "Shutdown requested: {Reason}")]
    private static partial void LogShutdown(ILogger logger, string reason);

    [LoggerMessage(5, LogLevel.Debug, "Ignored node message {Kind}")]
    private static partial void LogIgnored(ILogger logger, string kind);
}

/// <summary>The fault codes a host replies with (IHO §12).</summary>
internal static class Faults
{
    public const string Restarting = "iho.host.unavailable";

    public const string Cancelled = "iho.request.cancelled";
    public const string ConnectorFault = "iho.connector.fault";
    public const string InstanceExists = "iho.instance.exists";
    public const string InstanceNotFound = "iho.instance.not_found";
    public const string NotImplemented = "iho.feature.not_implemented";
    public const string NotInitialized = "iho.instance.not_initialized";

    public static Reply Of(string code, string detail, Integration.Abstractions.Model.FailureCategory failure) =>
        new() { Fault = new Fault { Code = code, Detail = detail, Failure = ((Integration.Abstractions.Model.FailureCategory?)failure).ToProto() } };
}

/// <summary>A link to the node (one call): its two streams and what to dispose with it.</summary>
/// <param name="Reader">Messages from the node.</param>
/// <param name="Writer">Messages to the node.</param>
/// <param name="Owner">Disposed when the link ends (the call, its channel).</param>
internal sealed record HostLinkCall(IAsyncStreamReader<NodeToHost> Reader, IAsyncStreamWriter<HostToNode> Writer, IDisposable? Owner = null);

/// <summary>How a link ended.</summary>
internal enum LinkEnd
{
    /// <summary>No Welcome came (the node is not reachable).</summary>
    NotConnected,

    /// <summary>The node refused the session.</summary>
    Refused,

    /// <summary>The link dropped after Welcome.</summary>
    Lost,

    /// <summary>The node shut the host down, or the process is stopping.</summary>
    Shutdown,
}

/// <summary>The pauses between a host's attempts to open a link to the node.</summary>
internal interface IReconnectSchedule
{
    /// <summary>The pause before the next attempt, after a link ended this way.</summary>
    TimeSpan Next(LinkEnd end);

    /// <summary>The node welcomed the host: the next failure starts the pauses again.</summary>
    void Welcomed();
}
