using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Kernel.Protobuf;
using Watchpoint.Kernel.Results;
using Model = Watchpoint.Integration.Abstractions.Model;

namespace Watchpoint.Integrations.Hosting.Internal.Protocol;

/// <summary>
/// The node's side of one host's session (IHO §5): correlates requests and replies (with the timeouts of §5.2), ingests
/// observation batches through each instance's node sink and acknowledges them once flushed, and routes the host's health,
/// logs, metrics and context requests to the instance proxies.
/// </summary>
internal sealed class NodeHostSession
{
    /// <summary>The protocol versions the node speaks.</summary>
    public const uint MinProtocol = 1;

    /// <summary>The newest protocol version the node speaks.</summary>
    public const uint MaxProtocol = 1;

    private readonly Channel<NodeToHost> _outgoing = Channel.CreateUnbounded<NodeToHost>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Channel<ObservationBatch> _batches = Channel.CreateUnbounded<ObservationBatch>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<Reply>> _pending = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, TaskCompletionSource<InboundReply>> _inbound = new();
    private long _inboundIds;
    private readonly ConcurrentDictionary<string, RemoteConnector> _instances = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HostingOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly LinkedList<NodeToHost> _replay = new();
    private readonly byte[] _resumeToken = RandomNumberGenerator.GetBytes(32);
    private long _requestIds;
    private long _lastStatus;
    private ulong _seq;
    private ulong _lastIngestedBatch;
    private readonly SettledReports _settled;
    private uint _protocol;
    private volatile bool _attached;
    private volatile bool _closing;
    private Task? _ingesting;
    private CancellationTokenSource? _link;

    public NodeHostSession(string hostId, HostingOptions options, TimeProvider time, ILogger logger)
    {
        HostId = hostId;
        SessionId = Guid.CreateVersion7().ToString("D");
        _options = options;
        _time = time;
        _logger = logger;
        _lastStatus = time.GetTimestamp();
        _settled = new SettledReports(settled => Send(new NodeToHost { Settled = settled }), send => _ = SendSoonAsync(send));
    }

    public string HostId { get; }

    public string SessionId { get; }

    /// <summary>Gets the last status the host sent.</summary>
    public HostStatus? LastStatus { get; private set; }

    /// <summary>Gets when the host last sent its status (or the session opened), as a timestamp of the node's clock.</summary>
    public long LastStatusTimestamp => Interlocked.Read(ref _lastStatus);

    /// <summary>Gets the token a host gives to resume this session on a new link (IHO §5.4).</summary>
    public string ResumeToken => Convert.ToBase64String(_resumeToken);

    /// <summary>Gets whether a link to the host is open. A session whose link dropped waits to be resumed until it ends.</summary>
    public bool IsAttached => _attached;

    /// <summary>Gets or sets what is told when the link drops and the session waits to be resumed.</summary>
    public Action<NodeHostSession>? Detached { get; set; }

    /// <summary>Gets or sets what runs when the host sent its status (after <see cref="LastStatus"/> is updated).</summary>
    public Action? StatusReceived { get; set; }

    /// <summary>Gets or sets what completes the Welcome of each link (remote hosts: the site's package keys).</summary>
    public Action<Welcome>? Welcoming { get; set; }

    /// <summary>Gets or sets what answers a certificate renewal (remote hosts); without it the request is refused.</summary>
    public Func<string, CancellationToken, Task<CertificateIssued>>? RenewCertificate { get; set; }

    /// <summary>Gets the messages kept for a resume (written to the host, newest last; at most <see cref="ReplayCapacity"/>).</summary>
    internal const int ReplayCapacity = 4096;

    /// <summary>Gets whether the session has ended (closed, or its link lost without resume).</summary>
    public bool HasEnded => _ended.Task.IsCompleted;

    /// <summary>Gets a task that completes when the session ends.</summary>
    public Task Ended => _ended.Task;

    /// <summary>Gets the instances routed to this session (tests).</summary>
    public int InstanceCount => _instances.Count;

    /// <summary>The protocol both sides speak, or <see langword="null"/>.</summary>
    public static uint? Negotiate(Hello hello)
    {
        ArgumentNullException.ThrowIfNull(hello);
        var high = Math.Min(MaxProtocol, hello.MaxProtocol);
        return high >= Math.Max(MinProtocol, hello.MinProtocol) ? high : null;
    }

    /// <summary>Answers a refused Hello and ends the call.</summary>
    public static Task RefuseAsync(IServerStreamWriter<NodeToHost> writer, Error refusal) =>
        writer.WriteAsync(new NodeToHost { Seq = 1, Welcome = new Welcome { Accepted = false, Refusal = refusal.ToProto() } });

    /// <summary>Runs an accepted session on its first link, until the link drops or <paramref name="ct"/> is cancelled.</summary>
    /// <param name="protocol">The negotiated protocol.</param>
    /// <param name="reader">The host's messages after Hello.</param>
    /// <param name="writer">The messages to the host.</param>
    /// <param name="ct">Ends the session.</param>
    public Task RunAsync(uint protocol, IAsyncStreamReader<HostToNode> reader, IAsyncStreamWriter<NodeToHost> writer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(writer);
        _protocol = protocol;
        _ingesting = IngestLoopAsync();
        return RunLinkAsync(reader, writer, [Welcome(resumed: false)], ct);
    }

    /// <summary>Whether <paramref name="token"/> resumes this session (constant time).</summary>
    public bool Matches(string token)
    {
        try
        {
            return CryptographicOperations.FixedTimeEquals(_resumeToken, Convert.FromBase64String(token));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// Resumes a session that waits for its host (IHO §5.4) on a new link: the node sends again what the host did not receive
    /// (after <paramref name="lastNodeSeq"/>; requests excepted, they were failed when the link dropped). Returns
    /// <see langword="null"/> when that cannot be done (the session ended, or those messages are no longer kept).
    /// </summary>
    public Task? TryResume(ulong lastNodeSeq, IAsyncStreamReader<HostToNode> reader, IAsyncStreamWriter<NodeToHost> writer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(writer);
        List<NodeToHost> prefix = [Welcome(resumed: true)];
        lock (_replay)
        {
            if (HasEnded || _attached || lastNodeSeq > _seq || (_replay.First is { } oldest && oldest.Value.Seq > lastNodeSeq + 1) || (_replay.First is null && _seq > lastNodeSeq))
            {
                return null;
            }

            prefix.AddRange(_replay.Where(m => m.Seq > lastNodeSeq && !IsRequest(m)));
        }

        Interlocked.Exchange(ref _lastStatus, _time.GetTimestamp());
        return RunLinkAsync(reader, writer, prefix, ct);
    }

    /// <summary>Ends the session: what waited for the host fails, its instances learn the link is lost. Idempotent.</summary>
    public void Close()
    {
        _closing = true;
        try
        {
            _link?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The link just ended by itself.
        }

        End();
    }

    /// <summary>Drops the current link without ending the session (tests: the host resumes it).</summary>
    internal void DropLink() => _link?.Cancel();

    /// <summary>Asks the host to stop its connections and exit; the session ends with this link.</summary>
    public void Shutdown(string reason, TimeSpan grace)
    {
        _closing = true;
        Send(new NodeToHost { Shutdown = new Shutdown { Reason = reason, GraceSeconds = (uint)Math.Max(1, grace.TotalSeconds) } });
    }

    public void Register(RemoteConnector instance) => _instances[instance.InstanceId] = instance;

    public void Unregister(RemoteConnector instance) => _instances.TryRemove(instance.InstanceId, out _);

    public void Send(NodeToHost message) => _outgoing.Writer.TryWrite(message);

    /// <summary>
    /// Sends a request and waits for its reply. At <paramref name="cancelAt"/> (or when <paramref name="ct"/> is cancelled) the
    /// node asks the host to cancel it; past <paramref name="timeout"/> it gives up (<see cref="HostingErrors.LinkTimeout"/>).
    /// A link lost before the reply fails it with <see cref="HostingErrors.LinkLost"/>; it is never sent again.
    /// </summary>
    public async Task<Reply> RequestAsync(Request request, TimeSpan timeout, TimeSpan? cancelAt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var id = (ulong)Interlocked.Increment(ref _requestIds);
        request.Id = id;
        var reply = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = reply;
        if (HasEnded || !_attached)
        {
            _pending.TryRemove(id, out _);
            throw new HostLinkException(HostingErrors.LinkLost, Model.FailureCategory.ConnectionDown, $"The link to host {HostId} is down.");
        }

        Send(new NodeToHost { Request = request });
        using var cancelTimer = cancelAt is { } at ? _time.CreateTimer(_ => Cancel(id), null, at < TimeSpan.Zero ? TimeSpan.Zero : at, Timeout.InfiniteTimeSpan) : null;
        using var registration = ct.Register(() => Cancel(id));
        try
        {
            return await reply.Task.WaitAsync(timeout, _time, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Cancel(id);
            throw new HostLinkException(HostingErrors.LinkTimeout, Model.FailureCategory.Timeout, $"Host {HostId} did not reply to {request.KindCase} within {timeout}.");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>
    /// Forwards an inbound HTTP call to the host (IHO §5.3) and waits for its answer: <see langword="null"/> when none came
    /// within <paramref name="timeout"/>.
    /// </summary>
    /// <exception cref="HostLinkException">The link is down, or dropped before the answer.</exception>
    public async Task<InboundReply?> CallInboundAsync(InboundCall call, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        var id = (ulong)Interlocked.Increment(ref _inboundIds);
        call.Id = id;
        var reply = new TaskCompletionSource<InboundReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _inbound[id] = reply;
        try
        {
            if (HasEnded || !_attached)
            {
                throw new HostLinkException(HostingErrors.LinkLost, Model.FailureCategory.ConnectionDown, $"The link to host {HostId} is down.");
            }

            Send(new NodeToHost { Inbound = call });
            return await reply.Task.WaitAsync(timeout, _time, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            _inbound.TryRemove(id, out _);
        }
    }

    private void Cancel(ulong id)
    {
        if (_pending.ContainsKey(id))
        {
            Send(new NodeToHost { Request = new Request { Cancel = id } });
        }
    }

    private void Dispatch(HostToNode message)
    {
        switch (message.BodyCase)
        {
            case HostToNode.BodyOneofCase.Reply:
                if (_pending.TryRemove(message.Reply.RequestId, out var pending))
                {
                    pending.TrySetResult(message.Reply);
                }

                break;
            case HostToNode.BodyOneofCase.Observations:
                _batches.Writer.TryWrite(message.Observations);
                break;
            case HostToNode.BodyOneofCase.Health:
                Find(message.Health.InstanceId)?.OnHealth(message.Health);
                break;
            case HostToNode.BodyOneofCase.Logs:
                foreach (var logEvent in message.Logs.Events)
                {
                    Find(logEvent.InstanceId)?.OnLog(logEvent);
                }

                foreach (var (instance, dropped) in message.Logs.Dropped)
                {
                    Find(instance)?.OnLogsDropped(dropped);
                }

                break;
            case HostToNode.BodyOneofCase.Metrics:
                foreach (var metric in message.Metrics.Items)
                {
                    Find(metric.InstanceId)?.OnMetric(metric);
                }

                break;
            case HostToNode.BodyOneofCase.Context:
                _ = AnswerContextAsync(message.Context);
                break;
            case HostToNode.BodyOneofCase.InboundReply:
                if (_inbound.TryRemove(message.InboundReply.Id, out var inbound))
                {
                    inbound.TrySetResult(message.InboundReply);
                }

                break;
            case HostToNode.BodyOneofCase.RenewCertificate:
                _ = RenewAsync(message.RenewCertificate.CsrPem);
                break;
            case HostToNode.BodyOneofCase.Status:
                LastStatus = message.Status;
                Interlocked.Exchange(ref _lastStatus, _time.GetTimestamp());
                StatusReceived?.Invoke();
                break;
            default:
                HostingLog.MessageIgnored(_logger, HostId, message.BodyCase.ToString());
                break;
        }
    }

    private async Task RenewAsync(string csrPem)
    {
        CertificateIssued issued;
        try
        {
            issued = RenewCertificate is { } renew
                ? await renew(csrPem, CancellationToken.None).ConfigureAwait(false)
                : new CertificateIssued { Refusal = Error.Forbidden(HostingErrors.SessionRefused, ("host", HostId)).ToProto() };
        }
#pragma warning disable CA1031 // Any failure of the issuer is the host's refusal, the session goes on.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            HostingLog.MessageIgnored(_logger, HostId, "RenewCertificate: " + ex.GetType().Name);
            issued = new CertificateIssued { Refusal = Error.Internal("Certificate renewal failed: " + ex.Message).ToProto() };
        }

        Send(new NodeToHost { Certificate = issued });
    }

    private async Task AnswerContextAsync(ContextRequest request)
    {
        ContextReply reply;
        if (Find(request.InstanceId) is not { } instance)
        {
            reply = new ContextReply { Error = Error.NotFound("iho.instance.not_found", ("instance", request.InstanceId)).ToProto() };
        }
        else
        {
            reply = await instance.AnswerContextAsync(request).ConfigureAwait(false);
        }

        reply.Id = request.Id;
        Send(new NodeToHost { ContextReply = reply });
    }

    /// <summary>Batches in order: each item goes to its instance's node sink; once the sinks are flushed (durable), the ack goes back.</summary>
    private async Task IngestLoopAsync()
    {
        var ct = CancellationToken.None;
        await foreach (var batch in _batches.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (batch.Batch <= _lastIngestedBatch)
            {
                // Sent again after a resume: its ack was replayed (or is on its way).
                continue;
            }

            _lastIngestedBatch = batch.Batch;
            List<RemoteConnector> touched = [];
            Dictionary<(RemoteConnector Instance, string Server, string? Device), List<uint>>? held = null;
            foreach (var (instance, lost) in batch.Dropped)
            {
                Find(instance)?.OnReportsLost((long)lost);
            }

            for (var i = 0; i < batch.Items.Count; i++)
            {
                var item = batch.Items[i];
                if (Find(item.InstanceId) is { } instance)
                {
                    var before = instance.HeldTotal;
                    instance.OnObservation(item, IsLateReplay(item, _time.GetUtcNow(), _options.ReplayAlarmCutoff));
                    if (!touched.Contains(instance))
                    {
                        touched.Add(instance);
                    }

                    if (instance.HeldTotal != before)
                    {
                        Hold(instance, item, i);
                    }
                }
            }

            var ack = new ObservationAck { Batch = batch.Batch };
            foreach (var instance in touched)
            {
                var counts = await instance.FlushSinkAsync(ct).ConfigureAwait(false);
                ack.Counts.Add(new SinkCounts { InstanceId = instance.InstanceId, Accepted = counts.Accepted, Rejected = counts.Rejected, UnknownDevices = counts.UnknownDevices });
            }

            // A flush does not wait for first states, nor in a cluster for a partition that has no owner now: their items are named apart too.
            for (var i = 0; i < batch.Items.Count; i++)
            {
                var item = batch.Items[i];
                if (item.Target() is { } target && touched.Find(t => t.InstanceId == item.InstanceId) is { } instance && instance.IsOnItsWay(target.Server, target.Device))
                {
                    Hold(instance, item, i);
                }
            }

            foreach (var items in held?.Values ?? Enumerable.Empty<List<uint>>())
            {
                ack.Held.Add(items);
            }

            // The ack never waits for held items: they would delay every other device and connection of the host.
            Send(new NodeToHost { Ack = ack });
            foreach (var ((instance, server, device), items) in held ?? [])
            {
                _ = SettleAsync(batch.Batch, instance, server, device, items);
            }

            void Hold(RemoteConnector instance, Observation item, int index)
            {
                if (item.Target() is not { } target)
                {
                    return;
                }

                var key = (instance, target.Server, target.Device);
                held ??= [];
                if (!held.TryGetValue(key, out var items))
                {
                    held[key] = items = [];
                }

                if (!items.Contains((uint)index))
                {
                    items.Add((uint)index);
                }
            }
        }
    }

    /// <summary>After a moment: the reports of a batch are settled one device after the other.</summary>
    private async Task SendSoonAsync(Action send)
    {
        await Task.Delay(SettledReports.Collect, _time).ConfigureAwait(false);
        send();
    }

    /// <summary>Tells the host once held items of a batch are settled; never when their connection stopped first (they are lost here).</summary>
    private async Task SettleAsync(ulong batch, RemoteConnector instance, string server, string? device, List<uint> items)
    {
        try
        {
            await instance.SettleAsync(server, device).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        _settled.Add(batch, items);
    }

    /// <summary>
    /// Whether an observation is an event a remote host buffered while its link was down and that happened more than
    /// <paramref name="cutoff"/> ago (IHO §10, <c>Hosts:ReplayAlarmCutoff</c>).
    /// </summary>
    internal static bool IsLateReplay(Observation item, DateTimeOffset now, TimeSpan cutoff) =>
        item.Replayed && item.BodyCase == Observation.BodyOneofCase.Event && item.Event.HasSourceTimeUs
        && WpValueProto.FromMicroseconds(item.Event.SourceTimeUs) < now - cutoff;

    private async Task RunLinkAsync(IAsyncStreamReader<HostToNode> reader, IAsyncStreamWriter<NodeToHost> writer, IReadOnlyList<NodeToHost> prefix, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _link = linked;
        _attached = true;
        var writing = WriteLoopAsync(writer, prefix, linked.Token);
        try
        {
            while (await reader.MoveNext(linked.Token).ConfigureAwait(false))
            {
                Dispatch(reader.Current);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or RpcException or IOException or InvalidOperationException)
        {
            // Link dropped or node stopping.
        }
        finally
        {
            _attached = false;
            await linked.CancelAsync().ConfigureAwait(false);
            await Quietly(writing).ConfigureAwait(false);
            _link = null;
            // The call's own token is cancelled whenever the host's end goes away: that is a dropped link too, not the end of
            // the session (Close and Shutdown end it).
            if (_closing || _options.ResumeWindow <= TimeSpan.Zero)
            {
                End();
            }
            else
            {
                Detach();
            }
        }

        if (HasEnded && _ingesting is { } ingesting)
        {
            await Quietly(ingesting).ConfigureAwait(false);
        }
    }

    /// <summary>The link dropped, the session waits to be resumed: requests outstanding fail (never sent again), instances keep running.</summary>
    private void Detach()
    {
        foreach (var (id, pending) in _pending)
        {
            pending.TrySetException(new HostLinkException(HostingErrors.LinkLost, Model.FailureCategory.ConnectionDown, $"The link to host {HostId} dropped before the reply."));
            _pending.TryRemove(id, out _);
        }

        Detached?.Invoke(this);
    }

    private NodeToHost Welcome(bool resumed)
    {
        var message = NewWelcome(resumed);
        Welcoming?.Invoke(message.Welcome);
        return message;
    }

    private NodeToHost NewWelcome(bool resumed) => new()
    {
        Welcome = new Welcome
        {
            Accepted = true,
            Protocol = _protocol,
            SessionId = SessionId,
            ResumeToken = ResumeToken,
            Resumed = resumed,
            NodeTimeUs = WpValueProto.ToMicroseconds(_time.GetUtcNow()),
            Limits = new HostLimits
            {
                MaxBatchItems = (uint)_options.MaxBatchItems,
                LogEventsPerSecond = (uint)_options.LogEventsPerSecond,
                StatusIntervalSeconds = (uint)Math.Max(1, _options.StatusInterval.TotalSeconds),
                BufferMaxBytes = (ulong)Math.Max(0, _options.RemoteBufferMaxBytes),
                BufferMaxAgeSeconds = (uint)Math.Clamp(_options.RemoteBufferMaxAge.TotalSeconds, 0, uint.MaxValue),
            },
        },
    };

    private static bool IsRequest(NodeToHost message) => message.BodyCase == NodeToHost.BodyOneofCase.Request && message.Request.KindCase != Request.KindOneofCase.Cancel;

    /// <summary>
    /// Writes the link's prefix (Welcome, seq 0; replayed messages, their own seq), then the queue: each message gets the next seq
    /// and is kept for a resume. Requests already failed (the link dropped while they waited in the queue) are not sent.
    /// </summary>
    private async Task WriteLoopAsync(IAsyncStreamWriter<NodeToHost> writer, IReadOnlyList<NodeToHost> prefix, CancellationToken ct)
    {
        foreach (var message in prefix)
        {
            await writer.WriteAsync(message, ct).ConfigureAwait(false);
        }

        await foreach (var message in _outgoing.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (IsRequest(message) && !_pending.ContainsKey(message.Request.Id))
            {
                continue;
            }

            lock (_replay)
            {
                message.Seq = ++_seq;
                _replay.AddLast(message);
                if (_replay.Count > ReplayCapacity)
                {
                    _replay.RemoveFirst();
                }
            }

            await writer.WriteAsync(message, ct).ConfigureAwait(false);
        }
    }

    private RemoteConnector? Find(string instance) => _instances.GetValueOrDefault(instance);

    private void End()
    {
        if (!_ended.TrySetResult())
        {
            return;
        }

        _outgoing.Writer.TryComplete();
        _batches.Writer.TryComplete();
        foreach (var (id, pending) in _pending)
        {
            pending.TrySetException(new HostLinkException(HostingErrors.LinkLost, Model.FailureCategory.ConnectionDown, $"The link to host {HostId} dropped before the reply."));
            _pending.TryRemove(id, out _);
        }

        foreach (var (id, inbound) in _inbound)
        {
            inbound.TrySetException(new HostLinkException(HostingErrors.LinkLost, Model.FailureCategory.ConnectionDown, $"The link to host {HostId} dropped before the reply."));
            _inbound.TryRemove(id, out _);
        }

        foreach (var instance in _instances.Values)
        {
            instance.OnLinkLost();
        }

        HostingLog.SessionEnded(_logger, HostId, SessionId);
    }

    private static async Task Quietly(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or RpcException or IOException or InvalidOperationException)
        {
            // The link is gone.
        }
    }
}

/// <summary>A request the host could not answer: link lost, timeout, or a fault in the host (code from IHO §12 or the host's fault codes).</summary>
internal sealed class HostLinkException : Exception
{
    public HostLinkException(string code, Model.FailureCategory failure, string message)
        : base(message)
    {
        Code = code;
        Failure = failure;
    }

    public HostLinkException()
        : this(HostingErrors.LinkLost, Model.FailureCategory.ConnectionDown, "The link to the host is down.")
    {
    }

    public HostLinkException(string message)
        : this(HostingErrors.LinkLost, Model.FailureCategory.ConnectionDown, message)
    {
    }

    public HostLinkException(string message, Exception innerException)
        : base(message, innerException)
    {
        Code = HostingErrors.LinkLost;
        Failure = Model.FailureCategory.ConnectionDown;
    }

    public string Code { get; }

    public Model.FailureCategory Failure { get; }
}
