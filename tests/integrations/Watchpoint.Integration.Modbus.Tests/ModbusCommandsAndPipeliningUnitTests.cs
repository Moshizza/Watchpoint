using System.Buffers.Binary;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Modbus.Engine;
using Watchpoint.Integration.Modbus.Mapping;
using Watchpoint.Integration.Modbus.Protocol;
using Watchpoint.Integration.Modbus.Transport;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Integration.Modbus.Tests;

public sealed class ModbusCommandsAndPipeliningUnitTests
{
    private sealed class FakeTransport : ITransport
    {
        public List<ModbusPdu> Sent { get; } = new();
        public bool IsConnected => true;
        public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task CloseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<ModbusPdu> SendAsync(byte unitId, ModbusPdu request, CancellationToken cancellationToken)
        {
            Sent.Add(request);
            return Task.FromResult(request);
        }
    }

    [Fact]
    public async Task MODB_U_024_Command_PulseExecution()
    {
        var transport = new FakeTransport();
        var time = TestTime.CreateProvider();

        var cmdDef = new CommandDefinition(
            Write: [new WriteActionDefinition("coil", 0, true)],
            Pulse: new PulseDefinition(100, [new WriteActionDefinition("coil", 0, false)]),
            Verify: null);

        var target = new DeviceHandle(new DeviceKey("u1", "d1"), "ac.door", "1.0", new Dictionary<string, WpValue>(), []);
        var cmd = new ConnectorCommand(Guid.NewGuid(), target, "open", new Dictionary<string, WpValue>(), time.GetUtcNow().AddMinutes(1), 1, CommandPriority.Normal);

        // How long it lasts and what ends it: MODB-U-048 to MODB-U-051.
        await CommandMapper.ExecuteCommandAsync(transport, 1, cmdDef, cmd, (t, a, q) => Task.FromResult(ReadOnlyMemory<byte>.Empty), time, cancellationToken: CancellationToken.None);
        transport.Sent.Count.ShouldBe(1);
        CommandMapper.TryPulseLength(cmdDef.Pulse!, cmd.Arguments, out var length).ShouldBeTrue();
        length.ShouldBe(TimeSpan.FromMilliseconds(100));
        await CommandMapper.EndPulseAsync(transport, 1, cmdDef, cmd, CancellationToken.None);

        transport.Sent.Count.ShouldBe(2);
        transport.Sent[0].FunctionCode.ShouldBe(FunctionCodes.WriteSingleCoil);
        BinaryPrimitives.ReadUInt16BigEndian(transport.Sent[0].Data.Span.Slice(2, 2)).ShouldBe((ushort)0xFF00);
        transport.Sent[1].FunctionCode.ShouldBe(FunctionCodes.WriteSingleCoil);
        BinaryPrimitives.ReadUInt16BigEndian(transport.Sent[1].Data.Span.Slice(2, 2)).ShouldBe((ushort)0x0000);
    }

    [Fact]
    public async Task MODB_U_025_Command_VerificationFailure()
    {
        var transport = new FakeTransport();
        var time = TestTime.CreateProvider();

        var cmdDef = new CommandDefinition(
            Write: [new WriteActionDefinition("coil", 0, true)],
            Pulse: null,
            Verify: new VerifyDefinition("coil", 0, true, 200));

        var target = new DeviceHandle(new DeviceKey("u1", "d1"), "ac.door", "1.0", new Dictionary<string, WpValue>(), []);
        var cmd = new ConnectorCommand(Guid.NewGuid(), target, "open", new Dictionary<string, WpValue>(), time.GetUtcNow().AddMinutes(1), 1, CommandPriority.Normal);

        var task = CommandMapper.ExecuteCommandAsync(transport, 1, cmdDef, cmd, (t, a, q) => Task.FromResult(new ReadOnlyMemory<byte>(new byte[] { 0x00 })), time, cancellationToken: CancellationToken.None);
        time.Advance(TimeSpan.FromMilliseconds(300));

        await Should.ThrowAsync<InvalidOperationException>(() => task);
    }

    [Fact]
    public async Task MODB_U_026_ModbusTcpClient_Pipelining()
    {
        await using var server = new ModbusTestServer();
        var client = new ModbusTcpClient("127.0.0.1", server.Port, maxInFlight: 4);
        await client.ConnectAsync(CancellationToken.None);

        var pdu = ModbusPdu.BuildReadRequest(FunctionCodes.ReadHoldingRegisters, 0, 1);
        var tasks = Enumerable.Range(0, 10).Select(_ => client.SendAsync(1, pdu, CancellationToken.None)).ToArray();

        var responses = await Task.WhenAll(tasks);
        responses.Length.ShouldBe(10);
        foreach (var r in responses)
        {
            r.FunctionCode.ShouldBe(FunctionCodes.ReadHoldingRegisters);
        }

        await client.DisposeAsync();
    }

    [Fact]
    public async Task MODB_U_032_A_request_over_TCP_times_out_although_the_connector_clock_stands_still()
    {
        await using var server = new ModbusTestServer();
        server.InjectedDelay = TimeSpan.FromSeconds(30);
        var settings = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            host = "127.0.0.1",
            port = server.Port,
            requestTimeout = "PT0.1S",
            units = new[] { new { unitId = 1, key = "u1", template = "energy-meter-basic.json" } },
        });
        using var context = new TestConnectorContext(settings, TestTime.CreateProvider(), new Dictionary<string, string>());
        await using var connector = new ModbusConnector();
        (await connector.InitializeAsync(context, TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();

        var refresh = connector.RefreshAsync(new RefreshScope([], true), TestContext.Current.CancellationToken).AsTask();

        await refresh.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, TestContext.Current.CancellationToken);
        context.Sink.Properties.ShouldNotContain(p => p.Quality == Quality.Good);
    }

    [Fact]
    public async Task MODB_U_027_ModbusTcpClient_Timeout()
    {
        await using var server = new ModbusTestServer();
        server.InjectedDelay = TimeSpan.FromSeconds(2);

        var time = TestTime.CreateProvider();
        var client = new ModbusTcpClient("127.0.0.1", server.Port, requestTimeout: TimeSpan.FromMilliseconds(50), timeProvider: time);
        await client.ConnectAsync(CancellationToken.None);

        var pdu = ModbusPdu.BuildReadRequest(FunctionCodes.ReadHoldingRegisters, 0, 1);
        var sendTask = client.SendAsync(1, pdu, CancellationToken.None);

        time.Advance(TimeSpan.FromMilliseconds(100));

        await Should.ThrowAsync<TimeoutException>(() => sendTask);
        await client.DisposeAsync();
    }

    [Fact]
    public async Task MODB_U_028_ModbusTcpClient_DisconnectFailsPending()
    {
        await using var server = new ModbusTestServer();
        server.InjectedDelay = TimeSpan.FromSeconds(5);

        var client = new ModbusTcpClient("127.0.0.1", server.Port, requestTimeout: TimeSpan.FromSeconds(10));
        await client.ConnectAsync(CancellationToken.None);

        var pdu = ModbusPdu.BuildReadRequest(FunctionCodes.ReadHoldingRegisters, 0, 1);
        var sendTask = client.SendAsync(1, pdu, CancellationToken.None);

        await client.CloseAsync(CancellationToken.None);

        await Should.ThrowAsync<IOException>(() => sendTask);
        await client.DisposeAsync();
    }

    [Fact]
    public async Task MODB_U_031_Protocol_trace_of_requests_and_responses()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new ModbusTestServer();
        server.HoldingRegisters[10] = 0x1234;
        var logger = new SwitchedLogger();
        await using var client = new ModbusTcpClient("127.0.0.1", server.Port, logger: logger);
        await client.ConnectAsync(ct);

        // Off: nothing is logged, nor formatted.
        await client.SendAsync(1, ModbusPdu.BuildReadRequest(FunctionCodes.ReadHoldingRegisters, 10, 1), ct);
        logger.Lines.ShouldBeEmpty();

        // On, on the running transport: one line for the request, one for its response, one for an exception.
        logger.Tracing = true;
        await client.SendAsync(1, ModbusPdu.BuildReadRequest(FunctionCodes.ReadHoldingRegisters, 10, 1), ct);
        logger.Lines.ShouldBe(["PROTOCOL SENT: unit 1 function 3 address 10, 5 bytes: 03000A0001", "PROTOCOL RECEIVED: unit 1 function 3 address 10, 4 bytes: 03021234"]);
        server.InjectedExceptionCode = 2;
        await Should.ThrowAsync<ModbusException>(() => client.SendAsync(1, ModbusPdu.BuildWriteSingleRegister(11, 1), ct));
        logger.Lines[^1].ShouldBe("PROTOCOL RECEIVED: unit 1 function 6 address 11, exception code 2");

        // The payload shown is bounded, its size is not.
        await client.SendAsync(1, ModbusPdu.BuildReadRequest(FunctionCodes.ReadHoldingRegisters, 0, 100), ct);
        logger.Lines[^1].ShouldStartWith("PROTOCOL RECEIVED: unit 1 function 3 address 0, 202 bytes: 03C8");
        logger.Lines[^1].ShouldEndWith("…");
        logger.Lines[^1].Length.ShouldBeLessThan(220);
    }

    /// <summary>A logger whose trace level the test switches, as the runtime does (IRT §8.1).</summary>
    private sealed class SwitchedLogger : ILogger
    {
        public bool Tracing { get; set; }

        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel > LogLevel.Trace || Tracing;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }
}
