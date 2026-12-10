using System.Net;
using Makaretu.Dns;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;

namespace Watchpoint.Api.Internal.Discovery;

/// <summary>
/// Advertises the node on the local network (spec DSK §10, <c>Watchpoint.Discovery</c>): once the server listens,
/// announces <c>_watchpoint._tcp</c> on the main port twice, answers multicast DNS queries, and says goodbye when the
/// node stops. A node bound to loopback only, or without a usable socket, logs it and advertises nothing.
/// </summary>
internal sealed class DnsSdAdvertiser(
    Func<IMulticastSocket> openSocket,
    Func<IReadOnlyList<IPAddress>> addresses,
    IServer server,
    IHostApplicationLifetime lifetime,
    SystemInfo info,
    ISiteNameProvider? siteNames,
    TimeProvider time,
    ILogger<DnsSdAdvertiser> logger) : BackgroundService
{
    /// <summary>The API version advertised in TXT <c>v</c> (the <c>/api/v1</c> surface).</summary>
    public const string ApiVersion = "1";

    /// <summary>Delay between the two start-up announcements (RFC 6762 §8.3).</summary>
    public static readonly TimeSpan AnnounceInterval = TimeSpan.FromSeconds(1);

    /// <summary>The main endpoint chosen from the server's addresses: HTTPS first, any non-loopback host.</summary>
    /// <param name="serverAddresses">The bound addresses (<c>https://+:8443</c>, <c>http://0.0.0.0:5080</c>…).</param>
    /// <returns>The port and scheme, or <see langword="null"/> when the node listens on loopback only.</returns>
    public static (int Port, bool Tls)? MainEndpoint(IEnumerable<string> serverAddresses)
    {
        (int Port, bool Tls)? http = null;
        foreach (var raw in serverAddresses)
        {
            if (!Uri.TryCreate(raw.Replace("://+", "://0.0.0.0", StringComparison.Ordinal).Replace("://*", "://0.0.0.0", StringComparison.Ordinal), UriKind.Absolute, out var uri)
                || uri.IsLoopback)
            {
                continue;
            }

            if (uri.Scheme == Uri.UriSchemeHttps)
            {
                return (uri.Port, true);
            }

            if (uri.Scheme == Uri.UriSchemeHttp)
            {
                http ??= (uri.Port, false);
            }
        }

        return http;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!await StartedAsync(stoppingToken).ConfigureAwait(false))
        {
            return;
        }

        var endpoint = MainEndpoint(server.Features.Get<IServerAddressesFeature>()?.Addresses ?? []);
        if (endpoint is not { } main)
        {
            DiscoveryLog.NoEndpoint(logger);
            return;
        }

        IMulticastSocket socket;
        try
        {
            socket = openSocket();
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            DiscoveryLog.SocketFailed(logger, ex);
            return;
        }

        using (socket)
        {
            var hostName = Dns.GetHostName();
            var responder = new DnsSdResponder(() =>
                new DnsSdAdvert(info.NodeName, hostName, main.Port, main.Tls, siteNames?.GetSiteName(), ApiVersion, addresses()));
            DiscoveryLog.Advertising(logger, info.NodeName, main.Port);
            try
            {
                await RunAsync(socket, responder, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
            finally
            {
                await SendAsync(socket, responder.Announcement(goodbye: true), null, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private async Task RunAsync(IMulticastSocket socket, DnsSdResponder responder, CancellationToken ct)
    {
        var receiving = ReceiveLoopAsync(socket, responder, ct);
        await SendAsync(socket, responder.Announcement(), null, ct).ConfigureAwait(false);
        await Task.Delay(AnnounceInterval, time, ct).ConfigureAwait(false);
        await SendAsync(socket, responder.Announcement(), null, ct).ConfigureAwait(false);
        await receiving.ConfigureAwait(false);
    }

    private async Task ReceiveLoopAsync(IMulticastSocket socket, DnsSdResponder responder, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            byte[] datagram;
            IPEndPoint from;
            try
            {
                (datagram, from) = await socket.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (System.Net.Sockets.SocketException ex) when (ex.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionReset)
            {
                // Windows reports the ICMP "port unreachable" of an earlier unicast answer on the next receive.
                continue;
            }
            catch (System.Net.Sockets.SocketException ex)
            {
                // Discovery is optional: it stops, the node does not (an unhandled exception would stop the host).
                DiscoveryLog.ReceiveFailed(logger, ex);
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            Message query;
            try
            {
                query = (Message)new Message().Read(datagram);
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or ArgumentException or InvalidOperationException or IndexOutOfRangeException or NotSupportedException)
            {
                continue;
            }

            if (responder.Answer(query) is not { } response)
            {
                continue;
            }

            if (from.Port != UdpMulticastSocket.Port)
            {
                // Legacy unicast query (RFC 6762 §6.7): answered to the querier with its id and questions.
                response.Id = query.Id;
                response.Questions.AddRange(query.Questions);
                await SendAsync(socket, response, from, ct).ConfigureAwait(false);
            }
            else
            {
                await SendAsync(socket, response, null, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task SendAsync(IMulticastSocket socket, Message message, IPEndPoint? to, CancellationToken ct)
    {
        try
        {
            await socket.SendAsync(message.ToByteArray(), to, ct).ConfigureAwait(false);
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            DiscoveryLog.SendFailed(logger, ex);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task<bool> StartedAsync(CancellationToken ct)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var onStarted = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        using var onStopping = ct.Register(() => started.TrySetCanceled(ct));
        try
        {
            await started.Task.ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}

/// <summary>Log events of site discovery (2030–2039).</summary>
internal static partial class DiscoveryLog
{
    [LoggerMessage(EventId = 2030, Level = LogLevel.Information, Message = "Advertising node {NodeName} on the local network (_watchpoint._tcp, port {Port})")]
    public static partial void Advertising(ILogger logger, string nodeName, int port);

    [LoggerMessage(EventId = 2031, Level = LogLevel.Warning, Message = "Site discovery disabled: the multicast DNS socket cannot be opened")]
    public static partial void SocketFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2032, Level = LogLevel.Information, Message = "Site discovery not advertised: the node listens on loopback only")]
    public static partial void NoEndpoint(ILogger logger);

    [LoggerMessage(EventId = 2033, Level = LogLevel.Debug, Message = "Site discovery: a multicast DNS answer could not be sent")]
    public static partial void SendFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2034, Level = LogLevel.Warning, Message = "Site discovery stopped: the multicast DNS socket cannot receive")]
    public static partial void ReceiveFailed(ILogger logger, Exception exception);
}
