using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Watchpoint.IntegrationHost.Context;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Kernel.Protobuf;

namespace Watchpoint.IntegrationHost;

/// <summary>
/// The host's side of a host link session (IHO §5): sends Hello, runs the node's requests against the connector instances,
/// streams their observations, health, logs and metrics, and asks the node for store and secret values.
/// </summary>
internal sealed partial class HostSession : IAsyncDisposable
{
    private readonly HostOptions _options;
    private readonly ILogger _logger;
    private readonly Channel<HostToNode> _outgoing = Channel.CreateUnbounded<HostToNode>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<string, HostedInstance> _instances = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<ulong, CancellationTokenSource> _requests = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<ContextReply>> _contextCalls = new();
    private readonly CancellationTokenSource _closed = new();
    private long _contextIds;
    private ulong _seq;
    private volatile bool _shutdown;

    public HostSession(HostOptions options, TimeProvider time, ILoggerFactory loggers)
    {
        _options = options;
        Time = time;
        Loggers = loggers;
        _logger = loggers.CreateLogger("Watchpoint.IntegrationHost");
        Observations = new ObservationBatcher(Send, options.MaxBatchItems, options.MaxBufferedObservations);
        Logs = new LogShipper(Send, options.LogEventsPerSecond, time);
    }

    public TimeProvider Time { get; }

    public ILoggerFactory Loggers { get; }

    public ObservationBatcher Observations { get; }

    public LogShipper Logs { get; }

    public PackageContexts Packages { get; } = new();

    /// <summary>Gets a factory that replaces package loading (tests run connectors of the test process through the full link).</summary>
    public Func<Initialize, Integration.Abstractions.IConnector?>? ConnectorFactory { get; init; }

    /// <summary>Gets the instances currently loaded (tests).</summary>
    public int InstanceCount => _instances.Count;

    /// <summary>Runs the session until the node shuts the host down or the link is lost.</summary>
    /// <param name="reader">Messages from the node.</param>
    /// <param name="writer">Messages to the node.</param>
    /// <param name="ct">Stops the session (the process is stopping).</param>
    /// <returns>The exit code (<see cref="HostExitCodes"/>).</returns>
    public async Task<int> RunAsync(IAsyncStreamReader<NodeToHost> reader, IAsyncStreamWriter<HostToNode> writer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(writer);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _closed.Token);
        var writing = WriteLoopAsync(writer, linked.Token);
        Send(new HostToNode
        {
            Hello = new Hello
            {
                HostId = _options.HostId,
                MinProtocol = HostOptions.MinProtocol,
                MaxProtocol = HostOptions.MaxProtocol,
                Kind = HostKind.Isolated,
                HostVersion = typeof(HostSession).Assembly.GetName().Version?.ToString() ?? "0.0.0",
                Os = RuntimeInformation.OSDescription,
                Arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
                ProcessId = Environment.ProcessId,
                SessionToken = _options.SessionToken,
            },
        });

        var exit = HostExitCodes.LinkLost;
        try
        {
            if (!await reader.MoveNext(linked.Token).ConfigureAwait(false))
            {
                return exit;
            }

            if (reader.Current.BodyCase != NodeToHost.BodyOneofCase.Welcome || !reader.Current.Welcome.Accepted)
            {
                LogRefused(_logger, reader.Current.Welcome?.Refusal?.Code ?? reader.Current.BodyCase.ToString());
                return exit = HostExitCodes.Refused;
            }

            var welcome = reader.Current.Welcome;
            if (welcome.Limits is { } limits)
            {
                Observations.MaxBatchItems = limits.MaxBatchItems > 0 ? (int)limits.MaxBatchItems : Observations.MaxBatchItems;
                Logs.EventsPerSecond = limits.LogEventsPerSecond > 0 ? (int)limits.LogEventsPerSecond : Logs.EventsPerSecond;
            }

            LogWelcomed(_logger, welcome.SessionId, welcome.Protocol);
            var status = StatusLoopAsync(TimeSpan.FromSeconds(welcome.Limits?.StatusIntervalSeconds is > 0 and var s ? s : 10), linked.Token);
            while (await reader.MoveNext(linked.Token).ConfigureAwait(false))
            {
                Dispatch(reader.Current);
            }

            exit = _shutdown ? HostExitCodes.Shutdown : HostExitCodes.LinkLost;
            await status.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or RpcException or IOException)
        {
            exit = _shutdown || ct.IsCancellationRequested ? HostExitCodes.Shutdown : HostExitCodes.LinkLost;
        }
        finally
        {
            await StopAllAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            foreach (var call in _contextCalls.Values)
            {
                call.TrySetException(new OperationCanceledException("The link to the node is closed."));
            }

            Observations.Close();
            _outgoing.Writer.TryComplete();
            await linked.CancelAsync().ConfigureAwait(false);
            try
            {
                await writing.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or RpcException or IOException or InvalidOperationException)
            {
                // The link is gone.
            }

            LogEnded(_logger, exit);
        }

        return exit;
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
        _contextCalls[id] = reply;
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

    public async ValueTask DisposeAsync()
    {
        await StopAllAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        await _closed.CancelAsync().ConfigureAwait(false);
        _closed.Dispose();
    }

    private async Task WriteLoopAsync(IAsyncStreamWriter<HostToNode> writer, CancellationToken ct)
    {
        try
        {
            await foreach (var message in _outgoing.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                message.Seq = ++_seq;
                await writer.WriteAsync(message, ct).ConfigureAwait(false);
            }

            if (writer is IClientStreamWriter<HostToNode> client)
            {
                await client.CompleteAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is RpcException or IOException or InvalidOperationException)
        {
            await _closed.CancelAsync().ConfigureAwait(false);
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
                    call.TrySetResult(message.ContextReply);
                }

                break;
            case NodeToHost.BodyOneofCase.Ack:
                Observations.OnAck(message.Ack);
                break;
            case NodeToHost.BodyOneofCase.DeviceMap:
                if (_instances.TryGetValue(message.DeviceMap.InstanceId, out var instance))
                {
                    instance.Map.Apply(message.DeviceMap);
                }

                break;
            case NodeToHost.BodyOneofCase.Shutdown:
                _ = ShutdownAsync(message.Shutdown);
                break;
            default:
                LogIgnored(_logger, message.BodyCase.ToString());
                break;
        }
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
        catch (Exception ex)
        {
            var detail = _instances.TryGetValue(request.InstanceId, out var faulted) ? faulted.Mask(ex) : ex.GetType().FullName + ": " + ex.Message;
            reply = Faults.Of(Faults.ConnectorFault, detail, Integration.Abstractions.Model.FailureCategory.InternalError);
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
    }

    private async Task<Reply> ExecuteAsync(Request request, CancellationToken ct)
    {
        if (request.KindCase == Request.KindOneofCase.Initialize)
        {
            var created = new HostedInstance(request.InstanceId, this);
            if (!_instances.TryAdd(request.InstanceId, created))
            {
                return Faults.Of(Faults.InstanceExists, request.InstanceId, Integration.Abstractions.Model.FailureCategory.InvalidState);
            }

            try
            {
                return new Reply { Initialized = await created.InitializeAsync(request.Initialize, ct).ConfigureAwait(false) };
            }
            catch
            {
                _instances.TryRemove(request.InstanceId, out _);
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
            _instances.TryRemove(request.InstanceId, out _);
            await instance.DisposeAsync().ConfigureAwait(false);
            return new Reply { Ok = new Empty() };
        }

        return await instance.ExecuteAsync(request, ct).ConfigureAwait(false);
    }

    private async Task StopAllAsync(TimeSpan grace)
    {
        var instances = _instances.Values.ToList();
        _instances.Clear();
        using var timeout = new CancellationTokenSource(grace);
        await Task.WhenAll(instances.Select(i => i.StopAndDisposeAsync(timeout.Token))).ConfigureAwait(false);
    }

    [LoggerMessage(1, LogLevel.Error, "The node refused the session: {Reason}")]
    private static partial void LogRefused(ILogger logger, string reason);

    [LoggerMessage(2, LogLevel.Information, "Session {SessionId} open, protocol {Protocol}")]
    private static partial void LogWelcomed(ILogger logger, string sessionId, uint protocol);

    [LoggerMessage(3, LogLevel.Information, "Session ended, exit code {ExitCode}")]
    private static partial void LogEnded(ILogger logger, int exitCode);

    [LoggerMessage(4, LogLevel.Information, "Shutdown requested: {Reason}")]
    private static partial void LogShutdown(ILogger logger, string reason);

    [LoggerMessage(5, LogLevel.Debug, "Ignored node message {Kind}")]
    private static partial void LogIgnored(ILogger logger, string kind);
}

/// <summary>The fault codes a host replies with (IHO §12).</summary>
internal static class Faults
{
    public const string Cancelled = "iho.request.cancelled";
    public const string ConnectorFault = "iho.connector.fault";
    public const string InstanceExists = "iho.instance.exists";
    public const string InstanceNotFound = "iho.instance.not_found";
    public const string NotImplemented = "iho.feature.not_implemented";
    public const string NotInitialized = "iho.instance.not_initialized";

    public static Reply Of(string code, string detail, Integration.Abstractions.Model.FailureCategory failure) =>
        new() { Fault = new Fault { Code = code, Detail = detail, Failure = ((Integration.Abstractions.Model.FailureCategory?)failure).ToProto() } };
}
