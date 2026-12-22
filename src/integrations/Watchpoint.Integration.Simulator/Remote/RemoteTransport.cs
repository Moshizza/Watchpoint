using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Model;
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
    private readonly SemaphoreSlim _cursorGate = new(1, 1);
    private ulong _cursor;
    private TaskCompletionSource<JsonElement>? _pendingInventory;

    /// <summary>Whether the session is open (the server answered <c>welcome</c> and the socket is still connected).</summary>
    public bool IsConnected => _webSocket?.State == WebSocketState.Open;

    /// <summary>How long the server has to answer <c>hello</c> with <c>welcome</c> (C-SIM §7).</summary>
    internal static TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Key of the catch-up cursor in the connection store: the highest event <c>seq</c> applied.</summary>
    internal const string CursorKey = "cursor";

    public RemoteTransport(IConnectorContext context, SimulatorSettings settings)
    {
        _context = context;
        _settings = settings;
    }

    public async ValueTask ConnectAsync(CancellationToken ct)
    {
        _webSocket = new ClientWebSocket();
        var uri = new Uri(_settings.Url);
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
        // (wpsim paused) is not connected (C-SIM §7).
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
        handshake.CancelAfter(HandshakeTimeout);
        try
        {
            while (true)
            {
                var message = await ReceiveTextAsync(handshake.Token)
                    ?? throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely, "Closed before welcome");
                using var doc = JsonDocument.Parse(message);
                if (doc.RootElement.TryGetProperty("t", out var t) && t.GetString() == "welcome")
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"No welcome within {HandshakeTimeout.TotalSeconds:0} s");
        }

        var stored = await _context.Store.GetAsync(CursorKey, ct);
        _cursor = stored is { Length: sizeof(ulong) } ? BitConverter.ToUInt64(stored) : 0;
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
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public async ValueTask RunAsync(CancellationToken ct)
    {
        if (_webSocket == null)
        {
            return;
        }

        var buffer = new byte[64 * 1024];
        var ms = new MemoryStream();

        while (_webSocket.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            ms.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await _webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", ct);
                    return;
                }
                ms.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            var json = Encoding.UTF8.GetString(ms.ToArray());
            await HandleMessageAsync(json, ct);
        }
    }

    private async ValueTask HandleMessageAsync(string json, CancellationToken ct)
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
                    string device = root.GetProperty("device").GetString()!;
                    string ev = root.GetProperty("event").GetString()!;
                    var deviceKey = FindDeviceKey(device);
                    var payload = new Dictionary<string, WpValue>();
                    if (root.TryGetProperty("payload", out var pEl))
                    {
                        foreach (var prop in pEl.EnumerateObject())
                        {
                            payload[prop.Name] = SimMapping.ToWpValue(prop.Value);
                        }
                    }
                    // Exactly once across reconnects: an event at or below the cursor was applied already (a
                    // catch-up overlapping live delivery); the cursor is stored only after the sink flushed.
                    ulong seq = root.TryGetProperty("seq", out var seqEl) ? seqEl.GetUInt64() : 0;
                    if (seq != 0 && seq <= _cursor)
                    {
                        break;
                    }

                    DateTimeOffset? at = root.TryGetProperty("at", out var atEl) && atEl.TryGetDateTimeOffset(out var parsed)
                        ? parsed
                        : null;
                    _context.Sink.ReportEvent(deviceKey, ev, payload, at);
                    if (seq != 0)
                    {
                        await StoreCursorAsync(seq, ct);
                    }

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

    private async ValueTask StoreCursorAsync(ulong seq, CancellationToken ct)
    {
        await _cursorGate.WaitAsync(ct);
        try
        {
            await _context.Sink.FlushAsync(ct);
            _cursor = Math.Max(_cursor, seq);
            await _context.Store.SetAsync(CursorKey, BitConverter.GetBytes(_cursor), ct);
        }
        finally
        {
            _cursorGate.Release();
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
        return new DeviceKey("sim-root", nativeId);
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
        _cursorGate.Dispose();
    }
}
