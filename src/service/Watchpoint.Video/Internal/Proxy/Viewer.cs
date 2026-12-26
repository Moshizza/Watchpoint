using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using Watchpoint.Identity.Contracts;
using Watchpoint.Video.Internal.Gateway;
using Watchpoint.Video.Internal.Streams;

namespace Watchpoint.Video.Internal.Proxy;

/// <summary>Why a stream ended, as the client reads it in the close message (spec VID §4).</summary>
internal static class EndReasons
{
    public const string Left = "left";
    public const string SessionRevoked = "sessionRevoked";
    public const string RightLost = "rightLost";

    /// <summary>The session is over without anybody ending it: its longest time, or nobody used it.</summary>
    public const string SessionEnded = "sessionEnded";

    /// <summary>The camera or its connection was removed or disabled.</summary>
    public const string CameraGone = "cameraGone";

    /// <summary>The node cannot read who was signed out, and the sign-in the stream was asked for with is over (spec IDN §6.2).</summary>
    public const string Unconfirmed = "unconfirmed";
    public const string GatewayLost = "gatewayLost";
    public const string Protocol = "protocol";
    public const string Shutdown = "shutdown";
}

/// <summary>
/// One person who watches one stream (spec VID §4): the connection of the client on one side, the signalling of go2rtc on the other. The stream ends with the
/// connection, with the session and with the right.
/// </summary>
internal sealed class Viewer(string agent, TicketGrant grant, WebSocket client, IGatewayClient gateway, VideoRights rights, ISessionRegistry sessions, ICameras cameras, TimeProvider time, ILogger logger) : IDisposable
{
    public const int MaxMessageBytes = 64 * 1024;
    private const int MaxMessages = 200;
    private static readonly TimeSpan _checkEvery = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _answerWithin = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _closeWithin = TimeSpan.FromSeconds(1);

    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly TaskCompletionSource _answered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private string? _offer;
    private bool _mse;
    private volatile bool _ending;

    /// <summary>Gets the name under which go2rtc lists the viewer.</summary>
    public string Agent => agent;

    public TicketGrant Grant => grant;

    /// <summary>Gets a value indicating whether go2rtc said that it cannot send the stream.</summary>
    public bool Failed { get; private set; }

    public void Dispose() => _sending.Dispose();

    /// <summary>Serves the viewer until the stream ends.</summary>
    /// <param name="ct">The client is gone, or the node stops.</param>
    /// <returns>Why it ended.</returns>
    public async Task<string> RunAsync(CancellationToken ct)
    {
        WebSocket signalling;
        try
        {
            signalling = await gateway.OpenAsync(grant.Stream.Name, agent, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException or OperationCanceledException)
        {
            await CloseClientAsync(EndReasons.GatewayLost, Task.CompletedTask).ConfigureAwait(false);
            return EndReasons.GatewayLost;
        }

        using (signalling)
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            // Both sides are read until the end was agreed on: go2rtc has to answer, and a socket whose read is cancelled cannot say goodbye.
            // What goes to go2rtc is not cancelled before that either, also when the client is gone: that would cut the connection the end needs.
            using var stopReading = new CancellationTokenSource();
            var fromClient = FromClientAsync(signalling, stopReading.Token, ct);
            List<Task<string>> parts = [fromClient, FromGatewayAsync(signalling, stopReading.Token), WatchAsync(stop.Token)];
            var reason = await (await Task.WhenAny(parts).ConfigureAwait(false)).ConfigureAwait(false);

            lock (_gate)
            {
                _ending = true;
            }

            await Task.WhenAll(CloseClientAsync(reason, fromClient), EndMediaAsync(signalling)).ConfigureAwait(false);
            await stop.CancelAsync().ConfigureAwait(false);
            await stopReading.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(parts).ConfigureAwait(false);
            return reason;
        }
    }

    /// <summary>Reads what the client sends: one offer and one wish for MSE. Its addresses are not passed on; anything else ends the stream.</summary>
    private async Task<string> FromClientAsync(WebSocket signalling, CancellationToken untilAgreed, CancellationToken ct)
    {
        var buffer = new byte[MaxMessageBytes];
        try
        {
            for (var count = 0; count < MaxMessages; count++)
            {
                var (type, length) = await ReceiveAsync(client, buffer, ct).ConfigureAwait(false);
                if (type == WebSocketMessageType.Close)
                {
                    return EndReasons.Left;
                }

                var message = type == WebSocketMessageType.Text && length <= buffer.Length ? SignalMessage.Read(buffer.AsSpan(0, length)) : null;
                switch (message)
                {
                    case { Type: SignalMessage.Candidate }:
                        continue;
                    case { Type: SignalMessage.Offer } when Signalling.CleanOffer(message.Value) is { } offer:
                        if (!TryTakeOffer(offer))
                        {
                            return EndReasons.Protocol;
                        }

                        await signalling.SendAsync((message with { Value = offer }).ToBytes(), WebSocketMessageType.Text, true, untilAgreed).ConfigureAwait(false);
                        break;
                    case { Type: SignalMessage.Mse } when !_mse && Signalling.IsCodecs(message.Value):
                        _mse = true;
                        await signalling.SendAsync(message.ToBytes(), WebSocketMessageType.Text, true, untilAgreed).ConfigureAwait(false);
                        break;
                    default:
                        return EndReasons.Protocol;
                }
            }

            return EndReasons.Protocol;
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            return EndReasons.Left;
        }
    }

    /// <summary>One offer for each viewer, and none once the stream ends: only the last peer of a connection can be ended.</summary>
    private bool TryTakeOffer(string offer)
    {
        lock (_gate)
        {
            if (_ending || _offer is not null)
            {
                return false;
            }

            _offer = offer;
            return true;
        }
    }

    /// <summary>Passes on what go2rtc answers: the answer, its addresses, the MSE stream, and errors as one of our codes.</summary>
    private async Task<string> FromGatewayAsync(WebSocket signalling, CancellationToken ct)
    {
        var buffer = new byte[MaxMessageBytes];
        try
        {
            while (true)
            {
                var result = await signalling.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return EndReasons.GatewayLost;
                }

                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    await ToClientAsync(buffer.AsMemory(0, result.Count), WebSocketMessageType.Binary, result.EndOfMessage, ct).ConfigureAwait(false);
                    continue;
                }

                var length = result.Count;
                while (!result.EndOfMessage && length < buffer.Length)
                {
                    result = await signalling.ReceiveAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
                    length += result.Count;
                }

                if (!result.EndOfMessage || SignalMessage.Read(buffer.AsSpan(0, length)) is not { } message)
                {
                    return EndReasons.GatewayLost;
                }

                switch (message.Type)
                {
                    case SignalMessage.Answer when _answered.TrySetResult():
                    case SignalMessage.Candidate or SignalMessage.Mse:
                        await ToClientAsync(message.ToBytes(), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                        break;
                    case SignalMessage.Answer:
                        _ended.TrySetResult();
                        break;
                    case SignalMessage.Error:
                        Failed = true;
                        if (message.Value.StartsWith(SignalMessage.Offer, StringComparison.Ordinal))
                        {
                            // There is no answer to wait for.
                            _answered.TrySetResult();
                            _ended.TrySetResult();
                        }

                        await ToClientAsync(new SignalMessage(SignalMessage.Error, Signalling.ErrorCode(message.Value)).ToBytes(), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            return EndReasons.GatewayLost;
        }
    }

    /// <summary>Asks every second whether the session and the right are still there: that way it does not matter on which node they were taken away.</summary>
    private async Task<string> WatchAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_checkEvery, time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (sessions.IsRevoked(grant.Requester.Session))
                {
                    return EndReasons.SessionRevoked;
                }

                if (time.GetUtcNow() >= grant.Until)
                {
                    return EndReasons.SessionEnded;
                }

                if (!cameras.IsInUse(grant.Camera))
                {
                    return EndReasons.CameraGone;
                }

                if (sessions.MayMissRevocations && !(time.GetUtcNow() < grant.Requester.SignedUntil))
                {
                    return EndReasons.Unconfirmed;
                }

                if (!rights.Check(grant.Camera, grant.Requester, VideoRights.Live).IsSuccess)
                {
                    return EndReasons.RightLost;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Ended in another way.
        }

        return EndReasons.Shutdown;
    }

    private async Task ToClientAsync(ReadOnlyMemory<byte> data, WebSocketMessageType type, bool last, CancellationToken ct)
    {
        if (_ending)
        {
            return;
        }

        await _sending.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_ending)
            {
                await client.SendAsync(data, type, last, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException && !ct.IsCancellationRequested)
        {
            // The client is gone; its own side of the connection says so.
        }
        finally
        {
            _sending.Release();
        }
    }

    /// <summary>
    /// Ends what go2rtc sends. MSE ends with the connection. WebRTC goes on without it, so go2rtc first gets the offer that ends it; whatever goes wrong here is
    /// noticed by <see cref="GatewayMonitor"/>.
    /// </summary>
    private async Task EndMediaAsync(WebSocket signalling)
    {
        using var late = new CancellationTokenSource(_answerWithin, time);
        try
        {
            if (_offer is { } offer)
            {
                await _answered.Task.WaitAsync(late.Token).ConfigureAwait(false);
                if (!_ended.Task.IsCompleted)
                {
                    await signalling.SendAsync(new SignalMessage(SignalMessage.Offer, Signalling.EndingOffer(offer)).ToBytes(), WebSocketMessageType.Text, true, late.Token).ConfigureAwait(false);
                    await _ended.Task.WaitAsync(late.Token).ConfigureAwait(false);
                }
            }

            await signalling.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, late.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            VideoLog.EndNotConfirmed(logger, grant.Camera.Value);
        }
    }

    /// <summary>Tells the client why, and cuts the connection when it does not answer.</summary>
    private async Task CloseClientAsync(string reason, Task fromClient)
    {
        using var late = new CancellationTokenSource(_closeWithin, time);
        try
        {
            await _sending.WaitAsync(late.Token).ConfigureAwait(false);
            if (client.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await client.CloseOutputAsync(reason == EndReasons.Left ? WebSocketCloseStatus.NormalClosure : (WebSocketCloseStatus)4000, reason, late.Token).ConfigureAwait(false);
                await fromClient.WaitAsync(late.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            // It does not listen any more.
        }

        client.Abort();
    }

    private static async Task<(WebSocketMessageType Type, int Length)> ReceiveAsync(WebSocket socket, byte[] buffer, CancellationToken ct)
    {
        var length = 0;
        while (true)
        {
            if (length == buffer.Length)
            {
                return (WebSocketMessageType.Text, buffer.Length + 1);
            }

            var result = await socket.ReceiveAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
            length += result.Count;
            if (result.EndOfMessage || result.MessageType == WebSocketMessageType.Close)
            {
                return (result.MessageType, length);
            }
        }
    }
}
