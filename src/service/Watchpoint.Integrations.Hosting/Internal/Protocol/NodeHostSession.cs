using System.Collections.Concurrent;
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
    private readonly ConcurrentDictionary<string, RemoteConnector> _instances = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HostingOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private long _requestIds;
    private long _lastStatus;
    private ulong _seq;

    public NodeHostSession(string hostId, HostingOptions options, TimeProvider time, ILogger logger)
    {
        HostId = hostId;
        SessionId = Guid.CreateVersion7().ToString("D");
        _options = options;
        _time = time;
        _logger = logger;
        _lastStatus = time.GetTimestamp();
    }

    public string HostId { get; }

    public string SessionId { get; }

    /// <summary>Gets the last status the host sent.</summary>
    public HostStatus? LastStatus { get; private set; }

    /// <summary>Gets when the host last sent its status (or the session opened), as a timestamp of the node's clock.</summary>
    public long LastStatusTimestamp => Interlocked.Read(ref _lastStatus);

    /// <summary>Gets whether the session has ended (link lost or closed).</summary>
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

    /// <summary>Runs an accepted session until the link drops or <paramref name="ct"/> is cancelled.</summary>
    /// <param name="protocol">The negotiated protocol.</param>
    /// <param name="reader">The host's messages after Hello.</param>
    /// <param name="writer">The messages to the host.</param>
    /// <param name="ct">Ends the session.</param>
    public async Task RunAsync(uint protocol, IAsyncStreamReader<HostToNode> reader, IAsyncStreamWriter<NodeToHost> writer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(writer);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Send(new NodeToHost
        {
            Welcome = new Welcome
            {
                Accepted = true,
                Protocol = protocol,
                SessionId = SessionId,
                NodeTimeUs = WpValueProto.ToMicroseconds(_time.GetUtcNow()),
                Limits = new HostLimits { MaxBatchItems = (uint)_options.MaxBatchItems, LogEventsPerSecond = (uint)_options.LogEventsPerSecond, StatusIntervalSeconds = (uint)Math.Max(1, _options.StatusInterval.TotalSeconds) },
            },
        });
        var writing = WriteLoopAsync(writer, linked.Token);
        var ingesting = IngestLoopAsync(linked.Token);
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
            End();
            await linked.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(Quietly(writing), Quietly(ingesting)).ConfigureAwait(false);
        }
    }

    /// <summary>Asks the host to stop its connections and exit.</summary>
    public void Shutdown(string reason, TimeSpan grace) =>
        Send(new NodeToHost { Shutdown = new Shutdown { Reason = reason, GraceSeconds = (uint)Math.Max(1, grace.TotalSeconds) } });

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
        if (HasEnded)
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
            case HostToNode.BodyOneofCase.Status:
                LastStatus = message.Status;
                Interlocked.Exchange(ref _lastStatus, _time.GetTimestamp());
                break;
            default:
                HostingLog.MessageIgnored(_logger, HostId, message.BodyCase.ToString());
                break;
        }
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
    private async Task IngestLoopAsync(CancellationToken ct)
    {
        await foreach (var batch in _batches.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            List<RemoteConnector> touched = [];
            foreach (var item in batch.Items)
            {
                if (Find(item.InstanceId) is { } instance)
                {
                    instance.OnObservation(item);
                    if (!touched.Contains(instance))
                    {
                        touched.Add(instance);
                    }
                }
            }

            var ack = new ObservationAck { Batch = batch.Batch };
            foreach (var instance in touched)
            {
                var counts = await instance.FlushSinkAsync(ct).ConfigureAwait(false);
                ack.Counts.Add(new SinkCounts { InstanceId = instance.InstanceId, Accepted = counts.Accepted, Rejected = counts.Rejected, UnknownDevices = counts.UnknownDevices });
            }

            Send(new NodeToHost { Ack = ack });
        }
    }

    private async Task WriteLoopAsync(IAsyncStreamWriter<NodeToHost> writer, CancellationToken ct)
    {
        await foreach (var message in _outgoing.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            message.Seq = ++_seq;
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
