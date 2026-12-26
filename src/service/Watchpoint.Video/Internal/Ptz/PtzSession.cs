using System.Net.WebSockets;
using System.Text.Json;
using Watchpoint.Api.Contracts;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Proxy;
using Watchpoint.Video.Internal.Streams;

namespace Watchpoint.Video.Internal.Ptz;

/// <summary>
/// A connection to move one camera (spec VID §7): the client sends <see cref="PtzRequest"/>s, the node who has the camera and what was refused. What the client
/// moves stops when the connection ends, whatever ended it.
/// </summary>
internal sealed class PtzSession(PtzSessions sessions, TicketGrant grant, WebSocket client, AccessWatch watch, TimeProvider time) : IDisposable
{
    /// <summary>The most moves that reach the camera: 10 in a second. Of what comes faster, the newest counts.</summary>
    public static readonly TimeSpan Pace = TimeSpan.FromMilliseconds(100);

    private const int MaxMessageBytes = 4 * 1024;
    private const int MaxWaiting = 32;
    private static readonly TimeSpan _closeWithin = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _lookEvery = TimeSpan.FromSeconds(1);

    private readonly Guid _source = Guid.NewGuid();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly SemaphoreSlim _look = new(1, 1);
    private readonly SemaphoreSlim _arrived = new(0);
    private readonly LinkedList<PtzRequest> _waiting = new();
    private PtzState? _told;

    public void Dispose()
    {
        _sending.Dispose();
        _look.Dispose();
        _arrived.Dispose();
    }

    /// <summary>Serves the client until the connection ends.</summary>
    /// <param name="ct">The client is gone, or the node stops.</param>
    /// <returns>Why it ended.</returns>
    public async Task<string> RunAsync(CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reading = ReadAsync(ct);
        List<Task<string>> parts = [reading, MoveAsync(stop.Token), LookAsync(stop.Token), watch.UntilLostAsync(grant, VideoRights.Ptz, stop.Token)];
        var reason = EndReasons.Shutdown;
        try
        {
            reason = await (await Task.WhenAny(parts).ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally
        {
            // Also after an error, and first of all: a client that does not answer must not hold up the stop.
            await stop.CancelAsync().ConfigureAwait(false);
            var ended = sessions.EndAsync(grant.Camera, grant.Requester, _source, reason == EndReasons.RightLost);
            await CloseAsync(reason, reading).ConfigureAwait(false);
            await ended.ConfigureAwait(false);
        }

        await Task.WhenAll(parts).ConfigureAwait(false);
        return reason;
    }

    /// <summary>Takes what the client sends. Moves that wait are replaced by a newer one: a joystick speaks faster than a camera turns.</summary>
    private async Task<string> ReadAsync(CancellationToken ct)
    {
        var buffer = new byte[MaxMessageBytes];
        try
        {
            while (true)
            {
                var (type, length) = await ClientSocket.ReceiveAsync(client, buffer, ct).ConfigureAwait(false);
                if (type == WebSocketMessageType.Close)
                {
                    return EndReasons.Left;
                }

                if (type != WebSocketMessageType.Text || length > buffer.Length || Read(buffer.AsSpan(0, length)) is not { } request || !TryQueue(request))
                {
                    return EndReasons.Protocol;
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            return EndReasons.Left;
        }
    }

    private static PtzRequest? Read(ReadOnlySpan<byte> json)
    {
        try
        {
            return JsonSerializer.Deserialize<PtzRequest>(json, ApiJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private bool TryQueue(PtzRequest request)
    {
        lock (_waiting)
        {
            if (request.Action is PtzAction.Move or PtzAction.Stop && _waiting.Last is { Value.Action: PtzAction.Move } older)
            {
                older.Value = request;
                return true;
            }

            if (_waiting.Count == MaxWaiting)
            {
                return false;
            }

            _waiting.AddLast(request);
        }

        _arrived.Release();
        return true;
    }

    /// <summary>Runs the operations one after the other, moves not faster than <see cref="Pace"/>.</summary>
    private async Task<string> MoveAsync(CancellationToken ct)
    {
        long number = 0;
        var next = time.GetTimestamp();
        try
        {
            while (true)
            {
                await _arrived.WaitAsync(ct).ConfigureAwait(false);
                if (IsMoveNext() && time.GetElapsedTime(time.GetTimestamp(), next) is { } early && early > TimeSpan.Zero)
                {
                    // It stays in the queue meanwhile, where a newer one can take its place.
                    await Task.Delay(early, time, ct).ConfigureAwait(false);
                }

                var request = Take();
                if (request.Action == PtzAction.Move)
                {
                    next = time.GetTimestamp() + (long)(Pace.TotalSeconds * time.TimestampFrequency);
                }

                PtzOperation? operation = null;
                if (request.Action != PtzAction.Release && !request.ToOperation().TryGetValue(out operation, out _))
                {
                    return EndReasons.Protocol;
                }

                // Not cancelled when the client leaves: then nobody would know whether the camera moves. The stop comes after it.
                var done = await sessions.RunAsync(grant.Camera, grant.Requester, operation, _source, ++number, CancellationToken.None).ConfigureAwait(false);
                if (!done.IsSuccess)
                {
                    await SendAsync(new PtzErrorMessage("error", done.Error.Code.Value), ct).ConfigureAwait(false);
                }

                // At once when it changed hands, not only at the next look.
                var mine = _told?.By == grant.Requester.User.Value;
                if (operation is null || (done.IsSuccess ? !mine : mine || _told?.By is null))
                {
                    await TellAsync(ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            return EndReasons.Shutdown;
        }
    }

    private bool IsMoveNext()
    {
        lock (_waiting)
        {
            return _waiting.First is { Value.Action: PtzAction.Move };
        }
    }

    private PtzRequest Take()
    {
        lock (_waiting)
        {
            var first = _waiting.First!.Value;
            _waiting.RemoveFirst();
            return first;
        }
    }

    /// <summary>Tells the client who has the camera, also while it does nothing: whoever loses it knows within a second.</summary>
    private async Task<string> LookAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_lookEvery, time);
        try
        {
            do
            {
                await TellAsync(ct).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Ended in another way.
        }

        return EndReasons.Shutdown;
    }

    private async Task TellAsync(CancellationToken ct)
    {
        await _look.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Without an answer nobody knows who has it: what was said last stays.
            if (await sessions.StateAsync(grant.Camera, ct).ConfigureAwait(false) is { } state && state != _told)
            {
                _told = state;
                await SendAsync(new PtzStateMessage("state", state.Name, state.Until, state.By == grant.Requester.User.Value), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _look.Release();
        }
    }

    private async Task SendAsync<T>(T message, CancellationToken ct)
    {
        await _sending.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Not cancelled: that would cut the connection, and the client would not hear why it ends. One that takes nothing is cut by the end.
            await client.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message, ApiJson.Options), WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            // The client is gone; its own side of the connection says so.
        }
        finally
        {
            _sending.Release();
        }
    }

    /// <summary>Tells the client why, and cuts the connection when it does not answer.</summary>
    private async Task CloseAsync(string reason, Task reading)
    {
        using var late = new CancellationTokenSource(_closeWithin, time);
        try
        {
            await _sending.WaitAsync(late.Token).ConfigureAwait(false);
            if (client.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await client.CloseOutputAsync(reason == EndReasons.Left ? WebSocketCloseStatus.NormalClosure : ClientSocket.Ended, reason, late.Token).ConfigureAwait(false);
                await reading.WaitAsync(late.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            // It does not listen any more.
        }

        client.Abort();
    }
}

/// <summary>Who has the camera, for a client that moves it.</summary>
/// <param name="Type"><c>state</c>.</param>
/// <param name="By">Their name, or <see langword="null"/> when nobody has it.</param>
/// <param name="Until">Until when, if they do not move it any more.</param>
/// <param name="Mine">Whether it is the client's own person.</param>
internal sealed record PtzStateMessage(string Type, string? By, DateTimeOffset? Until, bool Mine);

/// <summary>What was not done, for a client that moves a camera.</summary>
/// <param name="Type"><c>error</c>.</param>
/// <param name="Error">The code.</param>
internal sealed record PtzErrorMessage(string Type, string Error);
