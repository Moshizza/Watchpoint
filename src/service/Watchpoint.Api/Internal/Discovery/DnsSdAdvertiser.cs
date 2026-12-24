using System.Net;
using System.Net.Sockets;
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

    /// <summary>Wait before a failed socket is opened again; doubles up to <see cref="MaxReopenDelay"/>.</summary>
    public static readonly TimeSpan FirstReopenDelay = TimeSpan.FromSeconds(1);

    /// <summary>The longest wait between two attempts to open the socket again.</summary>
    public static readonly TimeSpan MaxReopenDelay = TimeSpan.FromMinutes(5);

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
        catch (Exception ex) when (ex is SocketException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            DiscoveryLog.SocketFailed(logger, ex);
            return;
        }

        var hostName = Dns.GetHostName();
        var responder = new DnsSdResponder(() =>
            new DnsSdAdvert(info.NodeName, hostName, main.Port, main.Tls, siteNames?.GetSiteName(), ApiVersion, addresses()));
        DiscoveryLog.Advertising(logger, info.NodeName, main.Port);
        var delay = FirstReopenDelay;
        try
        {
            while (true)
            {
                using (socket)
                {
                    try
                    {
                        if (await RunAsync(socket, responder, stoppingToken).ConfigureAwait(false))
                        {
                            delay = FirstReopenDelay; // It worked for a while: a new failure starts over.
                        }
                    }
                    finally
                    {
                        if (stoppingToken.IsCancellationRequested)
                        {
                            await SendAsync(socket, responder.Announcement(goodbye: true), null, CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                }

                // The socket failed: open a new one, waiting twice as long after each attempt.
                IMulticastSocket? reopened = null;
                while (reopened is null)
                {
                    await Task.Delay(delay, time, stoppingToken).ConfigureAwait(false);
                    delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxReopenDelay.Ticks));
                    try
                    {
                        reopened = openSocket();
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        DiscoveryLog.ReopenFailed(logger, ex);
                    }
                }

                socket = reopened;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Announces and answers until the socket fails; returns whether it received anything.</summary>
    private async Task<bool> RunAsync(IMulticastSocket socket, DnsSdResponder responder, CancellationToken ct)
    {
        var receiving = ReceiveLoopAsync(socket, responder, ct);
        await SendAsync(socket, responder.Announcement(), null, ct).ConfigureAwait(false);
        await Task.Delay(AnnounceInterval, time, ct).ConfigureAwait(false);
        await SendAsync(socket, responder.Announcement(), null, ct).ConfigureAwait(false);
        return await receiving.ConfigureAwait(false);
    }

    private async Task<bool> ReceiveLoopAsync(IMulticastSocket socket, DnsSdResponder responder, CancellationToken ct)
    {
        var received = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            byte[] datagram;
            IPEndPoint from;
            try
            {
                (datagram, from) = await socket.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
            {
                // Windows reports the ICMP "port unreachable" of an earlier unicast answer, or an over-long datagram, this way.
                continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                DiscoveryLog.ReceiveFailed(logger, ex);
                return received;
            }

            received = true;
            try
            {
                await AnswerAsync(socket, responder, datagram, from, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Anyone can send: whatever fails on a datagram costs that datagram only.
                DiscoveryLog.DatagramFailed(logger, ex);
            }
        }
    }

    private async Task AnswerAsync(IMulticastSocket socket, DnsSdResponder responder, byte[] datagram, IPEndPoint from, CancellationToken ct)
    {
        if (DnsSdQuery.Read(datagram) is not { } query || responder.Answer(query) is not { } response)
        {
            return;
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

    private async Task SendAsync(IMulticastSocket socket, Message message, IPEndPoint? to, CancellationToken ct)
    {
        try
        {
            await socket.SendAsync(message.ToByteArray(), to, ct).ConfigureAwait(false);
        }
        catch (SocketException ex)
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

    [LoggerMessage(EventId = 2034, Level = LogLevel.Warning, Message = "Site discovery: the multicast DNS socket cannot receive; it is opened again")]
    public static partial void ReceiveFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2035, Level = LogLevel.Debug, Message = "Site discovery: the multicast DNS socket cannot be opened again yet")]
    public static partial void ReopenFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2036, Level = LogLevel.Debug, Message = "Site discovery: a datagram could not be handled")]
    public static partial void DatagramFailed(ILogger logger, Exception exception);
}
