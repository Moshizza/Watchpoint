using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Shouldly;
using Watchpoint.Integration.Modbus.Protocol;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Registry.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.ContractTests.Integrations;

/// <summary>Modbus TCP connections for the contract tests.</summary>
internal static class Modbus
{
    /// <summary>The connector's own project source (its <c>manifest.json</c> and content folders, C-SIM §3 pattern
    /// generalised: <see cref="ConnectorPackage"/>'s doc comment on why this must not be the shared test output).</summary>
    public static string ContentSource => Path.Combine(ContractNode.RepositoryRoot(), "src", "integrations", "Watchpoint.Integration.Modbus");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Creates a Modbus connection against <paramref name="server"/> using the bundled
    /// <c>generic-io-8di-8do</c> template, waits until connected and its inventory imported.</summary>
    public static async Task<ConnectionId> ConnectAsync(ContractNode node, RelayModbusServer server, byte unitId = 1)
    {
        var settings = $$"""
            { "host": "127.0.0.1", "port": {{server.Port}}, "units": [ { "unitId": {{unitId}}, "template": "templates/generic-io-8di-8do.json" } ] }
            """;
        using var document = System.Text.Json.JsonDocument.Parse(settings);
        var manager = node.Get<IConnectionManager>();
        var created = await manager.CreateAsync(new NewConnection(LocalizedName.Of("Modbus " + Guid.NewGuid().ToString("N")[..6]),
            PackageId.FromTrusted(ModbusPackage.Id), null, "modbus.server", document.RootElement.Clone(), new Dictionary<string, string>(),
            node.Get<IRegistryReader>().Root(), AutoImport: true, StartNow: true), Builders.Context, Ct);
        created.IsSuccess.ShouldBeTrue(created.IsSuccess ? null : created.Error.Code.Value + " " + created.Error.DeveloperDetail + " "
            + string.Join(", ", created.Error.FieldErrors.Select(f => $"{f.Path}:{f.Code.Value}")));
        await Eventually.UntilAsync(() => manager.GetStatus(created.Value).State == ConnectionState.Connected, TestTimeouts.Container,
            "the Modbus connection connected", ct: Ct);
        (await manager.DescribeAndReconcileAsync(created.Value, Ct)).IsSuccess.ShouldBeTrue();
        await Eventually.UntilAsync(() => node.Get<IRegistryReader>().GetServersOfConnection(created.Value).Count > 0, TestTimeouts.Container, "imported", ct: Ct);
        return created.Value;
    }

    /// <summary>The device <paramref name="nativeId"/> ("do-1" by default, a <c>generic.binary-output</c> relay) of a Modbus connection.</summary>
    public static DeviceId DeviceId(ContractNode node, ConnectionId connection, string nativeId = "do-1")
    {
        var registry = node.Get<IRegistryReader>();
        return registry.GetServersOfConnection(connection)
            .Select(s => registry.FindDeviceByNativeId(s.Id, nativeId))
            .First(d => d.IsSuccess).Value.Id;
    }
}

/// <summary>
/// A minimal real Modbus TCP server (coils and discrete inputs only — enough for the bundled
/// <c>generic-io-8di-8do</c> template's digital I/O): answers <c>ReadCoils</c>, <c>ReadDiscreteInputs</c> and
/// <c>WriteSingleCoil</c> over real sockets, like a relay module would.
/// </summary>
internal sealed class RelayModbusServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly bool[] _coils = new bool[16];
    private readonly bool[] _discreteInputs = new bool[16];
    private readonly Lock _lock = new();

    public RelayModbusServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptClientsAsync);
    }

    public int Port { get; }

    /// <summary>Reads a coil directly (what a real device's own state would be, independent of what the connector last polled).</summary>
    public bool Coil(int address)
    {
        lock (_lock)
        {
            return _coils[address];
        }
    }

    private async Task AcceptClientsAsync()
    {
        try
        {
            while (!_cts.Token.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, _cts.Token));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        await using (var stream = client.GetStream())
        {
            var buffer = new byte[4096];
            var offset = 0;
            while (!ct.IsCancellationRequested)
            {
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                if (read == 0)
                {
                    break;
                }

                offset += read;
                while (offset > 0 && MbapFrame.TryDecode(buffer.AsSpan(0, offset), out var tid, out _, out var pdu, out var consumed))
                {
                    Array.Copy(buffer, consumed, buffer, 0, offset - consumed);
                    offset -= consumed;
                    var response = MbapFrame.Encode(tid, 1, Process(pdu));
                    await stream.WriteAsync(response, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }
            }
        }
    }

    private ModbusPdu Process(ModbusPdu request)
    {
        lock (_lock)
        {
            switch (request.FunctionCode)
            {
                case FunctionCodes.ReadCoils:
                    return ReadBits(request, _coils);
                case FunctionCodes.ReadDiscreteInputs:
                    return ReadBits(request, _discreteInputs);
                case FunctionCodes.WriteSingleCoil:
                    {
                        var address = BinaryPrimitives.ReadUInt16BigEndian(request.Data.Span[..2]);
                        var value = BinaryPrimitives.ReadUInt16BigEndian(request.Data.Span.Slice(2, 2));
                        _coils[address] = value == 0xFF00;
                        return request;
                    }

                default:
                    return new ModbusPdu((byte)(request.FunctionCode | 0x80), new byte[] { 0x01 });
            }
        }
    }

    private static ModbusPdu ReadBits(ModbusPdu request, bool[] bits)
    {
        var address = BinaryPrimitives.ReadUInt16BigEndian(request.Data.Span[..2]);
        var quantity = BinaryPrimitives.ReadUInt16BigEndian(request.Data.Span.Slice(2, 2));
        var byteCount = (quantity + 7) / 8;
        var response = new byte[1 + byteCount];
        response[0] = (byte)byteCount;
        for (var i = 0; i < quantity; i++)
        {
            if (bits[address + i])
            {
                response[1 + (i / 8)] |= (byte)(1 << (i % 8));
            }
        }

        return new ModbusPdu(request.FunctionCode, response);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch
        {
        }

        _cts.Dispose();
    }
}
