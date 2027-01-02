using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Sdk.Resilience;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.Integration.Simulator.Mapping;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Simulator.Remote;

public sealed class RemoteTransport : IAsyncDisposable
{
    private readonly IConnectorContext _context;
    private readonly SimulatorSettings _settings;
    private ClientWebSocket? _webSocket;
    private readonly Dictionary<string, TaskCompletionSource<JsonElement>> _pendingCommands = new();
    private readonly object _sync = new();
    private readonly EventCursor _cursor;
    private readonly SimTrace _trace;
    private string _peer = string.Empty;
    private TaskCompletionSource<JsonElement>? _pendingInventory;

    /// <summary>The most events reported before the cursor is stored.</summary>
    private const int MaxReported = 1000;

    /// <summary>Events reported since the cursor was stored; used by the handling of messages only.</summary>
    private readonly Dictionary<ulong, DeviceKey> _reported = [];

    /// <summary>Events that came while a catch-up runs, by <c>seq</c>; used by the handling of messages only.</summary>
    private readonly SortedDictionary<ulong, JsonElement> _arrived = [];

    /// <summary>The catch-ups asked for in this session that are not answered.</summary>
    private int _catchUps;
    private CancellationTokenSource? _catchUpLimit;

    /// <summary>The server of each device as the last inventory said: known before the platform has imported the devices.</summary>
    private volatile Dictionary<string, string> _serverOf = new(StringComparer.Ordinal);

    /// <summary>Whether the session is open (the server answered <c>welcome</c> and the socket is still connected).</summary>
    public bool IsConnected => _webSocket?.State == WebSocketState.Open;

    /// <summary>Gets or sets what is told after each message of the server, its <c>ping</c> every 15 s included.</summary>
    internal Action? Alive { get; set; }

    /// <summary>How long the server has to answer <c>hello</c> with <c>welcome</c> (C-SIM §7).</summary>
    internal static TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long the server has to answer <c>catchUp</c> up to its <c>catchUpDone</c> (C-SIM §7).</summary>
    internal static TimeSpan CatchUpTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How long the server may say nothing: three of its pings (C-SIM §7). Then the session is lost, though the socket looks open.</summary>
    internal TimeSpan SilenceLimit { get; init; } = TimeSpan.FromSeconds(45);

    internal RemoteTransport(IConnectorContext context, SimulatorSettings settings, EventCursor cursor, SimTrace trace)
    {
        _trace = trace;
        _cursor = cursor;
        _context = context;
        _settings = settings;
    }

    public async ValueTask ConnectAsync(CancellationToken ct)
    {
        _webSocket = new ClientWebSocket();
        Volatile.Write(ref _catchUps, 0);
        _arrived.Clear();
        _reported.Clear();
        _catchUpLimit?.Dispose();
        _catchUpLimit = new CancellationTokenSource();
        var uri = new Uri(_settings.Url);
        _peer = uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
        await _webSocket.ConnectAsync(uri, ct);

        var helloMsg = new Dictionary<string, object?>
        {
            ["t"] = "hello",
            ["v"] = 1,
        };
        if (!string.IsNullOrEmpty(_settings.Token))
        {
            helloMsg["token"] = _settings.Token;
        }

        await SendMessageAsync(helloMsg, ct);

        // The session exists only once the server answered: a server that accepts sockets but does not answer
        // (wpsim paused) is not connected (C-SIM §7). It then tells its inventory, before anything is reported: a report names
        // the device's server, and the first ones come before the platform has imported the devices. What the server sends in
        // between is not lost: the refresh and the catch-up after connecting ask for it.
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
        handshake.CancelAfter(HandshakeTimeout);
        try
        {
            while (true)
            {
                var message = await ReceiveTextAsync(handshake.Token)
                    ?? throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely, "Closed before the session was open");
                using var doc = JsonDocument.Parse(message);
                var type = doc.RootElement.TryGetProperty("t", out var t) ? t.GetString() : null;
                if (type == "welcome")
                {
                    await SendMessageAsync(new Dictionary<string, object?> { ["t"] = "inventory" }, handshake.Token);
                }
                else if (type == "inventory")
                {
                    RememberServers(doc.RootElement);
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"No welcome and inventory within {HandshakeTimeout.TotalSeconds:0} s");
        }

        await _cursor.LoadAsync(ct);
    }

    /// <summary>Reads one text message; null when the server closed the socket.</summary>
    private async Task<string?> ReceiveTextAsync(CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await _webSocket!.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            ms.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);
        _trace.Received(_peer, ms.GetBuffer().AsSpan(0, (int)ms.Length));
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>Asks for the events after the cursor. Those that come until the answer is complete wait for it (<see cref="HandleMessage"/>).</summary>
    public async ValueTask CatchUpAsync(CancellationToken ct)
    {
        if (!IsConnected || _catchUpLimit is not { } limit)
        {
            return;
        }

        Interlocked.Increment(ref _catchUps);
        limit.CancelAfter(CatchUpTimeout);
        await SendMessageAsync(new Dictionary<string, object?> { ["t"] = "catchUp", ["afterSeq"] = _cursor.CatchUpAfter }, ct);
    }

    /// <summary>
    /// Handles the messages of the session until it ends. They are received apart: the cursor is stored once for all events that came
    /// while it was stored before, so a slow store delays no event.
    /// </summary>
    public async ValueTask RunAsync(CancellationToken ct)
    {
        if (_webSocket == null || _catchUpLimit is not { } limit)
        {
            return;
        }

        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);

        // What was reported is stored although the connection stops: else the next instance reports it again.
        using var storing = new StopGrace(ct);
        var messages = Channel.CreateBounded<string>(new BoundedChannelOptions(MaxReported) { SingleReader = true, SingleWriter = true });
        var receiving = ReceiveAllAsync(messages.Writer, session.Token);
        try
        {
            while (await messages.Reader.WaitToReadAsync(session.Token))
            {
                try
                {
                    while (_reported.Count < MaxReported && messages.Reader.TryRead(out var json))
                    {
                        HandleMessage(json);
                        Alive?.Invoke();
                    }
                }
                finally
                {
                    if (_reported.Count > 0)
                    {
                        await _cursor.AdvanceAsync([.. _reported.Select(r => (r.Key, r.Value))], storing.Token);
                        _reported.Clear();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"No end of the catch-up within {CatchUpTimeout.TotalSeconds:0} s");
        }
        finally
        {
            await session.CancelAsync();
            await receiving;
        }
    }

    /// <summary>Receives until the session ends; the reader of the channel learns why.</summary>
    private async Task ReceiveAllAsync(ChannelWriter<string> messages, CancellationToken ct)
    {
        using var silence = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            while (_webSocket is { State: WebSocketState.Open } socket)
            {
                silence.CancelAfter(SilenceLimit);
                var text = await ReceiveTextAsync(silence.Token);

                // What the connector does with a message is not the silence of the server.
                silence.CancelAfter(Timeout.InfiniteTimeSpan);
                if (text is not { } json)
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", ct);
                    break;
                }

                await messages.WriteAsync(json, ct);
            }

            messages.TryComplete();
        }
        catch (OperationCanceledException) when (silence.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            messages.TryComplete(new TimeoutException($"Nothing from the server for {SilenceLimit.TotalSeconds:0} s"));
        }
#pragma warning disable CA1031 // Thrown by the reader.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            messages.TryComplete(ex);
        }
    }

    private void HandleMessage(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("t", out var tProp))
        {
            return;
        }

        string type = tProp.GetString()!;
        switch (type)
        {
            case "ping":
                _ = Task.Run(async () => await SendMessageAsync(new Dictionary<string, object?> { ["t"] = "pong" }, CancellationToken.None), CancellationToken.None);
                break;

            case "snapshot":
                {
                    // Reply to the refresh after connecting (and to targeted refreshes): current values of devices.
                    if (root.TryGetProperty("devices", out var devicesEl) && devicesEl.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var device in devicesEl.EnumerateObject())
                        {
                            var deviceKey = FindDeviceKey(device.Name);
                            if (device.Value.ValueKind != JsonValueKind.Object)
                            {
                                continue;
                            }

                            foreach (var prop in device.Value.EnumerateObject())
                            {
                                _context.Sink.ReportProperty(deviceKey, prop.Name, SimMapping.ToWpValue(prop.Value));
                            }
                        }
                    }

                    break;
                }

            case "change":
                {
                    string device = root.GetProperty("device").GetString()!;
                    var deviceKey = FindDeviceKey(device);
                    if (root.TryGetProperty("props", out var propsEl))
                    {
                        foreach (var prop in propsEl.EnumerateObject())
                        {
                            var wpVal = SimMapping.ToWpValue(prop.Value);
                            _context.Sink.ReportProperty(deviceKey, prop.Name, wpVal);
                        }
                    }
                    break;
                }

            case "event":
                {
                    // A live event can come before the answer to the catch-up, which has it too: applied at once, it would move the
                    // cursor past the earlier ones.
                    ulong seq = root.TryGetProperty("seq", out var seqEl) ? seqEl.GetUInt64() : 0;
                    if (seq != 0 && Volatile.Read(ref _catchUps) > 0)
                    {
                        _arrived.TryAdd(seq, root.Clone());
                    }
                    else
                    {
                        ReportEvent(seq, root);
                    }

                    break;
                }

            case "catchUpDone":
                {
                    if (Volatile.Read(ref _catchUps) == 0 || Interlocked.Decrement(ref _catchUps) > 0)
                    {
                        break;
                    }

                    _catchUpLimit?.CancelAfter(Timeout.InfiniteTimeSpan);
                    foreach (var (seq, message) in _arrived)
                    {
                        ReportEvent(seq, message);
                    }

                    _arrived.Clear();
                    break;
                }

            case "commandResult":
                {
                    string id = root.GetProperty("id").GetString()!;
                    lock (_sync)
                    {
                        if (_pendingCommands.TryGetValue(id, out var tcs))
                        {
                            tcs.TrySetResult(root.Clone());
                            _pendingCommands.Remove(id);
                        }
                    }
                    break;
                }

            case "inventory":
                {
                    RememberServers(root);
                    TaskCompletionSource<JsonElement>? pending;
                    lock (_sync)
                    {
                        pending = _pendingInventory;
                        _pendingInventory = null;
                    }
                    pending?.TrySetResult(root.Clone());
                    break;
                }
        }
    }

    /// <summary>
    /// Reports an event once across reconnects: one at or below the cursor was applied already (a catch-up overlapping live
    /// delivery) unless it was still held when an earlier instance stopped. The cursor is stored only after the sink flushed.
    /// </summary>
    private void ReportEvent(ulong seq, JsonElement message)
    {
        if (seq != 0 && (!_cursor.IsNew(seq) || _reported.ContainsKey(seq)))
        {
            return;
        }

        var deviceKey = FindDeviceKey(message.GetProperty("device").GetString()!);
        var payload = new Dictionary<string, WpValue>();
        if (message.TryGetProperty("payload", out var pEl))
        {
            foreach (var prop in pEl.EnumerateObject())
            {
                payload[prop.Name] = SimMapping.ToWpValue(prop.Value);
            }
        }

        DateTimeOffset? at = message.TryGetProperty("at", out var atEl) && atEl.TryGetDateTimeOffset(out var parsed) ? parsed : null;
        NumberedEvents.Report(_context.Sink, deviceKey, message.GetProperty("event").GetString()!, seq, at, payload);
        if (seq != 0)
        {
            _reported[seq] = deviceKey;
        }
    }

    public async ValueTask SendMessageAsync(object payload, CancellationToken ct)
    {
        if (_webSocket == null || _webSocket.State != WebSocketState.Open)
        {
            return;
        }

        string json = JsonSerializer.Serialize(payload);
        var bytes = Encoding.UTF8.GetBytes(json);
        _trace.Sent(_peer, (ReadOnlySpan<byte>)bytes);
        await _webSocket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
    }

    public async ValueTask<JsonElement> SendCommandAsync(string commandId, string device, string command, IReadOnlyDictionary<string, object?> args, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync)
        {
            _pendingCommands[commandId] = tcs;
        }

        var msg = new Dictionary<string, object?>
        {
            ["t"] = "command",
            ["id"] = commandId,
            ["device"] = device,
            ["command"] = command,
            ["args"] = args,
        };

        await SendMessageAsync(msg, ct);

        using (ct.Register(() => tcs.TrySetCanceled()))
        {
            return await tcs.Task;
        }
    }

    /// <summary>Requests the server's current inventory over the wire (C-SIM §7): the live servers and devices,
    /// reflecting anything changed on the server since connect (e.g. <c>/control/rename</c>).</summary>
    public async ValueTask<JsonElement> RequestInventoryAsync(CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync)
        {
            _pendingInventory = tcs;
        }

        await SendMessageAsync(new Dictionary<string, object?> { ["t"] = "inventory" }, ct);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using (timeout.Token.Register(() => tcs.TrySetCanceled()))
        {
            return await tcs.Task;
        }
    }

    private DeviceKey FindDeviceKey(string nativeId)
    {
        foreach (var d in _context.Devices.All)
        {
            if (d.Key.NativeId == nativeId)
            {
                return d.Key;
            }
        }

        return new DeviceKey(_serverOf.GetValueOrDefault(nativeId, "sim-root"), nativeId);
    }

    private void RememberServers(JsonElement inventory)
    {
        if (inventory.TryGetProperty("devices", out var devices))
        {
            _serverOf = (devices.Deserialize<List<SimDevice>>() ?? []).ToDictionary(d => d.NativeId, d => d.ServerNativeId, StringComparer.Ordinal);
        }
    }

    public async ValueTask DisconnectAsync(CancellationToken ct)
    {
        if (_webSocket != null)
        {
            try
            {
                if (_webSocket.State == WebSocketState.Open)
                {
                    await _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", ct);
                }
            }
            catch
            {
            }
            _webSocket.Dispose();
            _webSocket = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync(CancellationToken.None);
        _catchUpLimit?.Dispose();
    }
}
