using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.Logging;
using Watchpoint.Scripting.HostProtocol;
using Watchpoint.ScriptHost.Isolates;

namespace Watchpoint.ScriptHost;

/// <summary>One open link to the node: the session's two streams and what to dispose when it ends.</summary>
/// <param name="Responses">Messages from the node.</param>
/// <param name="Requests">Messages to the node.</param>
/// <param name="Owner">Disposed with the link.</param>
internal sealed record LinkCall(IAsyncStreamReader<NodeMessage> Responses, IClientStreamWriter<HostMessage> Requests, IDisposable Owner);

/// <summary>
/// The script host's session with the node (SCR §4): Hello with the one-time token, Welcome, then node messages dispatched to the
/// isolate pool and host messages written by one writer. A status every interval is the host's liveness signal. The host exits
/// when the node shuts it down or the link is lost (the node restarts it and deploys the scripts again).
/// </summary>
internal sealed partial class HostLinkClient(HostOptions options, TimeProvider time, ILogger logger) : IHostOutbox, IDisposable
{
    private readonly Channel<HostMessage> _outbox = Channel.CreateUnbounded<HostMessage>(new UnboundedChannelOptions { SingleReader = true });
    private IsolatePool? _pool;

    /// <summary>Gets the pool (tests).</summary>
    internal IsolatePool? Pool => _pool;

    // Unbounded on purpose: what is queued here is bounded by the per-script limits (queue, concurrency, pending calls, timers).
    public void Send(HostMessage message) => _outbox.Writer.TryWrite(message);

    /// <summary>Runs the session until shutdown or link loss.</summary>
    /// <param name="open">Opens the link.</param>
    /// <param name="ct">Stops the host.</param>
    /// <returns>The exit code.</returns>
    public async Task<int> RunAsync(Func<CancellationToken, LinkCall> open, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(open);
        using var linkStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var call = open(linkStop.Token);
        using var owner = call.Owner;
        var pool = _pool = new IsolatePool(this, time);
        var writer = WriteAsync(call.Requests, linkStop.Token);
        ITimer? status = null;
        try
        {
            Send(new HostMessage
            {
                Hello = new Hello
                {
                    MinProtocol = HostOptions.Protocol,
                    MaxProtocol = HostOptions.Protocol,
                    SessionToken = options.SessionToken,
                    ProcessId = Environment.ProcessId,
                    V8Version = ScriptIsolate.V8Version,
                    HostVersion = typeof(HostLinkClient).Assembly.GetName().Version?.ToString() ?? string.Empty,
                },
            });
            if (!await call.Responses.MoveNext(linkStop.Token).ConfigureAwait(false) || call.Responses.Current.BodyCase != NodeMessage.BodyOneofCase.Welcome)
            {
                Refused(logger);
                return HostExitCodes.Refused;
            }

            var welcome = call.Responses.Current.Welcome;
            var interval = TimeSpan.FromMilliseconds(welcome.StatusIntervalMs > 0 ? welcome.StatusIntervalMs : 10_000);
            Ready(logger, ScriptIsolate.V8Version);
            SendStatus();
            status = time.CreateTimer(_ => SendStatus(), null, interval, interval);
            while (await call.Responses.MoveNext(linkStop.Token).ConfigureAwait(false))
            {
                var message = call.Responses.Current;
                if (message.BodyCase == NodeMessage.BodyOneofCase.Shutdown)
                {
                    return HostExitCodes.Shutdown;
                }

                Dispatch(pool, message);
            }

            LinkLost(logger, "the node ended the session");
            return HostExitCodes.LinkLost;
        }
        catch (Exception ex) when (ex is RpcException or IOException or OperationCanceledException)
        {
            if (ct.IsCancellationRequested)
            {
                return HostExitCodes.Shutdown;
            }

            LinkLost(logger, ex.Message);
            return HostExitCodes.LinkLost;
        }
        finally
        {
            status?.Dispose();
            pool.Dispose();
            _outbox.Writer.TryComplete();
            await linkStop.CancelAsync().ConfigureAwait(false);
            try
            {
                await writer.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is RpcException or IOException or OperationCanceledException or InvalidOperationException)
            {
                // The link is gone.
            }
        }
    }

    public void Dispose() => _pool?.Dispose();

    /// <summary>Handles one node message.</summary>
    internal void Dispatch(IsolatePool pool, NodeMessage message)
    {
        switch (message.BodyCase)
        {
            case NodeMessage.BodyOneofCase.Deploy:
                _ = DeployAsync(pool, message.Deploy);
                break;
            case NodeMessage.BodyOneofCase.Undeploy:
                pool.Undeploy(message.Undeploy);
                break;
            case NodeMessage.BodyOneofCase.Invoke when Encoding.UTF8.GetByteCount(message.Invoke.Payload) > EffectiveLimits.MaxPayloadBytes:
                Send(new HostMessage
                {
                    InvocationResult = new InvocationResult
                    {
                        InvocationId = message.Invoke.InvocationId,
                        Ok = false,
                        Error = new ScriptError { Code = ScriptErrorCodes.PayloadTooLarge, Message = $"The payload exceeds {EffectiveLimits.MaxPayloadBytes} bytes." },
                    },
                });
                break;
            case NodeMessage.BodyOneofCase.Invoke:
                pool.Invoke(message.Invoke);
                break;
            case NodeMessage.BodyOneofCase.ApiResult:
                pool.Resolve(message.ApiResult);
                break;
            case NodeMessage.BodyOneofCase.Compile:
                // The compiler isolate (typescript.js) arrives with server compile (T8.05).
                Send(new HostMessage
                {
                    CompileResult = new CompileResult { RequestId = message.Compile.RequestId, Ok = false, Diagnostics = { ScriptErrorCodes.CompileFailed + ": the compiler isolate is not available in this host version." } },
                });
                break;
            default:
                // Inspector frames: debugging arrives with test mode (T8.06).
                break;
        }
    }

    private async Task DeployAsync(IsolatePool pool, Deploy deploy)
    {
        try
        {
            await pool.DeployAsync(deploy).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A failed deployment is reported to the node, never fatal to the host.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Send(new HostMessage
            {
                DeployResult = new DeployResult { RequestId = deploy.RequestId, Ok = false, Error = new ScriptError { Code = ScriptErrorCodes.ScriptError, Message = ex.Message } },
            });
        }
    }

    private void SendStatus()
    {
        if (_pool is not { } pool)
        {
            return;
        }

        var status = new Watchpoint.Scripting.HostProtocol.Status { ProcessMemoryBytes = (ulong)Process.GetCurrentProcess().WorkingSet64 };
        status.Scripts.AddRange(pool.Status());
        Send(new HostMessage { Status = status });
    }

    private async Task WriteAsync(IClientStreamWriter<HostMessage> requests, CancellationToken ct)
    {
        await foreach (var message in _outbox.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            await requests.WriteAsync(message, ct).ConfigureAwait(false);
        }
    }

    [LoggerMessage(3090, Microsoft.Extensions.Logging.LogLevel.Information, "Script host process ready (V8 {V8Version})")]
    private static partial void Ready(ILogger logger, string v8Version);

    [LoggerMessage(3091, Microsoft.Extensions.Logging.LogLevel.Error, "Script host process lost its link to the node: {Reason}")]
    private static partial void LinkLost(ILogger logger, string reason);

    [LoggerMessage(3092, Microsoft.Extensions.Logging.LogLevel.Error, "Script host process session refused by the node")]
    private static partial void Refused(ILogger logger);
}

/// <summary>The channel to the node's local script host link endpoint (as IHO §5.1).</summary>
internal static class LinkChannel
{
    public static Func<CancellationToken, LinkCall> Open(string endpoint) => ct =>
    {
        var channel = Create(endpoint);
        var call = new ScriptHostLink.ScriptHostLinkClient(channel).Session(cancellationToken: ct);
        return new LinkCall(call.ResponseStream, call.RequestStream, new Owner(call, channel));
    };

    public static GrpcChannel Create(string endpoint)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = OperatingSystem.IsWindows()
                ? async (_, ct) =>
                {
                    var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.ConnectAsync(ct).ConfigureAwait(false);
                    return pipe;
                }
            : async (_, ct) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(endpoint), ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
            KeepAlivePingDelay = TimeSpan.FromSeconds(10),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
        };
        return GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = handler, MaxReceiveMessageSize = 64 * 1024 * 1024, MaxSendMessageSize = 64 * 1024 * 1024 });
    }

    private sealed class Owner(IDisposable call, IDisposable channel) : IDisposable
    {
        public void Dispose()
        {
            call.Dispose();
            channel.Dispose();
        }
    }
}
