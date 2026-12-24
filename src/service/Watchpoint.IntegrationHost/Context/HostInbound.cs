using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Integrations.Loading;

namespace Watchpoint.IntegrationHost.Context;

/// <summary>
/// Inbound endpoints of an instance in an isolated host (IHO §5.3). HTTP routes are served by the node, which authenticates each
/// call with the connection's secrets and forwards it here as an <see cref="InboundCall"/>; TCP and UDP listeners run in this
/// process (UDP through the host's <see cref="UdpDispatcher"/>, so instances of the host can share a port). Everything registered
/// is released when the instance ends.
/// </summary>
internal sealed partial class HostInbound(string instance, HostSession session, IReadOnlySet<string> permissions, bool tcpEnabled, ILogger logger,
    TimeProvider? time = null, Action<long>? tcpRefused = null)
    : IInboundEndpoints, IAsyncDisposable
{
    /// <summary>The manifest permission of inbound TCP listeners.</summary>
    public const string InboundTcpPermission = "inboundTcp";

    /// <summary>The manifest permission of inbound UDP sockets.</summary>
    public const string InboundUdpPermission = "inboundUdp";

    private readonly ConcurrentDictionary<string, Func<InboundRequest, CancellationToken, ValueTask<InboundResponse>>> _routes = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private readonly List<InboundRegistration> _registrations = [];
    private bool _disposed;

    /// <summary>Asks the node to serve the route; calls arrive through <see cref="HandleAsync"/>.</summary>
    public async ValueTask<InboundRegistration> RegisterHttpAsync(string path, InboundAuth auth,
        Func<InboundRequest, CancellationToken, ValueTask<InboundResponse>> handler, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(auth);
        ArgumentNullException.ThrowIfNull(handler);
        var key = Normalize(path);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_routes.TryAdd(key, handler))
            {
                throw new InvalidOperationException($"Inbound path '{key}' is already registered.");
            }
        }

        ContextReply reply;
        try
        {
            reply = await session.CallContextAsync(new ContextRequest
            {
                InstanceId = instance,
                InboundRegister = new InboundHttpRoute { Path = key, AuthJson = JsonSerializer.Serialize(auth) },
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            _routes.TryRemove(key, out _);
            throw;
        }

        if (reply.Error is { } error)
        {
            _routes.TryRemove(key, out _);
            var message = $"{error.Code}: inbound path '{key}' was refused by the node.";
            throw error.Code.StartsWith("iho.inbound.path_in_use", StringComparison.Ordinal) ? new InvalidOperationException(message) : new ArgumentException(message, nameof(auth));
        }

        return Add(new InboundRegistration(reply.Address, async () =>
        {
            _routes.TryRemove(key, out _);
            try
            {
                await session.CallContextAsync(new ContextRequest { InstanceId = instance, InboundUnregister = key }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
            {
                // The link is gone: the node dropped the route with it.
            }
        }));
    }

    public ValueTask<InboundRegistration> RegisterTcpAsync(int port, IPAddress bindAddress, Func<Stream, CancellationToken, ValueTask> handler, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        ArgumentNullException.ThrowIfNull(handler);
        if (!permissions.Contains(InboundTcpPermission))
        {
            throw new UnauthorizedAccessException($"The connector's manifest does not declare the permission '{InboundTcpPermission}'.");
        }

        if (!tcpEnabled)
        {
            throw new UnauthorizedAccessException("Inbound TCP is not enabled in the connection settings (inboundTcp).");
        }

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        var listener = new TcpListener(bindAddress, port);
        listener.Start();
        var cts = new CancellationTokenSource();
        var limit = new InboundTcpLimit(time ?? TimeProvider.System);
        var loop = Task.Run(() => AcceptAsync(listener, handler, limit, cts.Token), CancellationToken.None);
        return ValueTask.FromResult(Add(new InboundRegistration(listener.LocalEndpoint.ToString()!, async () =>
        {
            await cts.CancelAsync().ConfigureAwait(false);
            listener.Stop();
            await loop.ConfigureAwait(false);
            cts.Dispose();
        })));
    }

    public ValueTask<InboundRegistration> RegisterUdpAsync(int port, IPAddress bindAddress, string? shareKey,
        Func<UdpDatagram, CancellationToken, ValueTask> handler, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        ArgumentNullException.ThrowIfNull(handler);
        if (!permissions.Contains(InboundUdpPermission))
        {
            throw new UnauthorizedAccessException($"The connector's manifest does not declare the permission '{InboundUdpPermission}'.");
        }

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        return ValueTask.FromResult(Add(session.Udp.Register(Guid.Empty, port, bindAddress, shareKey, handler)));
    }

    /// <summary>Runs a call the node forwarded: 404 without a route, 500 when the handler fails.</summary>
    public async Task<InboundReply> HandleAsync(InboundCall call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (!_routes.TryGetValue(Normalize(call.Path), out var handler))
        {
            return new InboundReply { Id = call.Id, StatusCode = 404 };
        }

        var headers = call.Headers.ToDictionary(h => h.Key, h => (IReadOnlyList<string>)[.. h.Value.Split(", ")], StringComparer.OrdinalIgnoreCase);
        var remote = IPAddress.TryParse(call.RemoteAddress, out var address) ? address : IPAddress.None;
        try
        {
            var response = await handler(new InboundRequest(call.Method, Normalize(call.Path), call.Query, headers, call.Body.Memory, remote), ct).ConfigureAwait(false);
            return new InboundReply
            {
                Id = call.Id,
                StatusCode = response.StatusCode,
                Body = Google.Protobuf.ByteString.CopyFrom(response.Body.Span),
                ContentType = response.ContentType ?? string.Empty,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogHandlerFailed(logger, ex, call.Path);
            return new InboundReply { Id = call.Id, StatusCode = 500 };
        }
    }

    public async ValueTask DisposeAsync()
    {
        InboundRegistration[] registrations;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            registrations = [.. _registrations];
            _registrations.Clear();
        }

        foreach (var registration in registrations)
        {
            await registration.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static string Normalize(string path) => path.Trim('/');

    private InboundRegistration Add(InboundRegistration registration)
    {
        lock (_lock)
        {
            if (!_disposed)
            {
                _registrations.Add(registration);
                return registration;
            }
        }

        _ = registration.DisposeAsync().AsTask();
        throw new ObjectDisposedException(nameof(HostInbound));
    }

    private async Task AcceptAsync(TcpListener listener, Func<Stream, CancellationToken, ValueTask> handler, InboundTcpLimit limit, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex)
            {
                // One failed accept (no file descriptor left, a connection aborted while queued) must not end the listener.
                if (!ct.IsCancellationRequested)
                {
                    LogHandlerFailed(logger, ex, "tcp");
                    await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }

                continue;
            }

            if (!limit.TryEnter(out var log))
            {
                client.Dispose();
                tcpRefused?.Invoke(limit.Refused);
                if (log)
                {
                    LogTcpRefused(logger, instance, InboundTcpLimit.MaxConnections);
                }

                continue;
            }

            _ = Task.Run(async () =>
            {
                using (client)
                {
                    try
                    {
                        await handler(client.GetStream(), ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        LogHandlerFailed(logger, ex, "tcp");
                    }
                    finally
                    {
                        limit.Exit();
                    }
                }
            }, CancellationToken.None);
        }
    }

    [LoggerMessage(EventId = 1847, Level = LogLevel.Warning, Message = "The inbound handler for {Path} failed")]
    private static partial void LogHandlerFailed(ILogger logger, Exception exception, string path);

    [LoggerMessage(EventId = 1854, Level = LogLevel.Warning, Message = "Connector {ConnectionId}: inbound TCP connections over the limit of {Limit} are closed (logged once a minute)")]
    private static partial void LogTcpRefused(ILogger logger, string connectionId, int limit);
}
