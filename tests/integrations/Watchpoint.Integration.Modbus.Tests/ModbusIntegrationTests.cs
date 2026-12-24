using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Modbus.Protocol;
using Watchpoint.Integration.Modbus.Transport;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Integration.Testing.Logging;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Integration.Modbus.Tests;

public sealed class ModbusIntegrationTests
{
    /// <summary>The log event of a unit whose read failed.</summary>
    private const int UnitOffline = 5202;

    [Fact]
    public async Task MODB_I_007_RealLoopback_ReadCoilsAndRegisters()
    {
        await using var server = new ModbusTestServer();
        server.Coils[0] = true;
        server.Coils[1] = false;
        server.HoldingRegisters[0] = 1234;

        var client = new ModbusTcpClient("127.0.0.1", server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var coilsPdu = ModbusPdu.BuildReadRequest(FunctionCodes.ReadCoils, 0, 2);
        var coilsResp = await client.SendAsync(1, coilsPdu, CancellationToken.None);
        coilsResp.Data.Span[1].ShouldBe((byte)0x01);

        var regsPdu = ModbusPdu.BuildReadRequest(FunctionCodes.ReadHoldingRegisters, 0, 1);
        var regsResp = await client.SendAsync(1, regsPdu, CancellationToken.None);
        System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(regsResp.Data.Span.Slice(1, 2)).ShouldBe((ushort)1234);

        await client.DisposeAsync();
    }

    [Fact]
    public async Task MODB_I_008_RealLoopback_WriteSingleAndMultipleRegisters()
    {
        await using var server = new ModbusTestServer();
        var client = new ModbusTcpClient("127.0.0.1", server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var writeSingle = ModbusPdu.BuildWriteSingleRegister(5, 555);
        await client.SendAsync(1, writeSingle, CancellationToken.None);
        server.HoldingRegisters[5].ShouldBe((ushort)555);

        var writeMulti = ModbusPdu.BuildWriteMultipleRegisters(10, new byte[] { 0x01, 0x00, 0x02, 0x00 });
        await client.SendAsync(1, writeMulti, CancellationToken.None);
        server.HoldingRegisters[10].ShouldBe((ushort)0x0100);
        server.HoldingRegisters[11].ShouldBe((ushort)0x0200);

        await client.DisposeAsync();
    }

    [Fact]
    public async Task MODB_I_004_RealLoopback_RtuOverTcp()
    {
        await using var server = new ModbusTestServer(rtuOverTcp: true);
        server.HoldingRegisters[0] = 777;

        var client = new ModbusTcpClient("127.0.0.1", server.Port, rtuOverTcp: true);
        await client.ConnectAsync(CancellationToken.None);

        var req = ModbusPdu.BuildReadRequest(FunctionCodes.ReadHoldingRegisters, 0, 1);
        var resp = await client.SendAsync(1, req, CancellationToken.None);
        System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(resp.Data.Span.Slice(1, 2)).ShouldBe((ushort)777);

        await client.DisposeAsync();
    }

    [Fact]
    public async Task MODB_I_005_Pymodbus_ContainerInteroperability()
    {
        const string image = "python:3.12-alpine@sha256:e064671ca452259bab50e8e2c7bd896e39e9a343bb06ca25234adf6fe18d0fc7";

        var container = new ContainerBuilder(image)
            .WithPortBinding(5020, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(5020))
            .WithCommand("sh", "-c", "pip install --no-cache-dir pymodbus==3.8.3 && python -c 'from pymodbus.server import StartAsyncTcpServer; from pymodbus.datastore import ModbusSequentialDataBlock, ModbusServerContext, ModbusSlaveContext; import asyncio; block = ModbusSequentialDataBlock(0, [100]*10); context = ModbusServerContext(slaves=ModbusSlaveContext(di=block, co=block, hr=block, ir=block), single=True); asyncio.run(StartAsyncTcpServer(context=context, address=(\"0.0.0.0\", 5020)))'")
            .Build();

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            await container.StartAsync(cts.Token);

            var mappedPort = container.GetMappedPublicPort(5020);
            var client = new ModbusTcpClient("127.0.0.1", mappedPort);
            await client.ConnectAsync(cts.Token);

            var req = ModbusPdu.BuildReadRequest(FunctionCodes.ReadHoldingRegisters, 0, 1);
            var resp = await client.SendAsync(1, req, cts.Token);
            System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(resp.Data.Span.Slice(1, 2)).ShouldBe((ushort)100);

            await client.DisposeAsync();
        }
        catch (DockerUnavailableException ex)
        {
            Assert.Skip($"Docker environment unavailable for pymodbus test: {ex.Message}");
        }
        finally
        {
            await container.DisposeAsync();
        }
    }

    [Fact]
    public async Task MODB_I_009_RealLoopback_ReconnectionAfterDrop()
    {
        var tempTemplatePath = Path.Combine(Path.GetTempPath(), $"modbus-reconn-{Guid.NewGuid():N}.json");
        var templateContent = """
        {
          "id": "tpl-reconn",
          "name": { "en": "Reconn Template" },
          "devices": [
            {
              "key": "door-1",
              "type": "ac.door",
              "points": [
                { "property": "state", "table": "coil", "address": 0, "dataType": "bit" }
              ]
            }
          ]
        }
        """;
        await File.WriteAllTextAsync(tempTemplatePath, templateContent, TestContext.Current.CancellationToken);

        try
        {
            var server = new ModbusTestServer();
            server.Coils[0] = true;

            var settingsJson = $$"""
            {
              "host": "127.0.0.1",
              "port": {{server.Port}},
              "units": [
                {
                  "unitId": 1,
                  "template": "{{tempTemplatePath.Replace("\\", "/")}}"
                }
              ]
            }
            """;
            var settings = JsonDocument.Parse(settingsJson).RootElement;
            var time = TestTime.CreateProvider();
            var connector = OnRealTcp(server.Port, time);

            using var context = new TestConnectorContext(settings, time, new Dictionary<string, string>());
            await connector.InitializeAsync(context, CancellationToken.None);
            await connector.StartAsync(CancellationToken.None);

            for (var i = 0; i < 50 && context.Health.Status != ConnectionStatus.Connected; i++)
            {
                time.Advance(TimeSpan.FromMilliseconds(50));
                await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, TestContext.Current.CancellationToken);
            }
            context.Health.Status.ShouldBe(ConnectionStatus.Connected);

            var port = server.Port;
            await server.DisposeAsync();

            time.Advance(TimeSpan.FromMilliseconds(600));
            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, TestContext.Current.CancellationToken);

            var newServer = new ModbusTestServer(port: port);
            newServer.Coils[0] = true;

            for (var i = 0; i < 50 && context.Health.Status != ConnectionStatus.Connected; i++)
            {
                time.Advance(TimeSpan.FromMilliseconds(100));
                await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, TestContext.Current.CancellationToken);
            }

            context.Health.Status.ShouldBe(ConnectionStatus.Connected);

            await connector.StopAsync(CancellationToken.None);
            await newServer.DisposeAsync();
        }
        finally
        {
            if (File.Exists(tempTemplatePath)) File.Delete(tempTemplatePath);
        }
    }

    [Fact]
    public async Task MODB_I_001_ThreeUnits_TwoHundredPoints_PollingAndChangesReported()
    {
        var templatePaths = new[]
        {
            WriteGeneratedTemplate("u1", 70),
            WriteGeneratedTemplate("u2", 70),
            WriteGeneratedTemplate("u3", 60),
        };

        try
        {
            await using var server = new ModbusTestServer();
            for (ushort i = 0; i < 70; i++) server.HoldingRegisters[i] = (ushort)(1000 + i);
            for (ushort i = 0; i < 70; i++) server.HoldingRegisters[1000 + i] = (ushort)(2000 + i);
            for (ushort i = 0; i < 60; i++) server.HoldingRegisters[2000 + i] = (ushort)(3000 + i);

            var settingsJson = $$"""
            {
              "host": "127.0.0.1",
              "port": {{server.Port}},
              "units": [
                { "unitId": 1, "template": "{{templatePaths[0].Replace("\\", "/")}}", "offset": 0 },
                { "unitId": 2, "template": "{{templatePaths[1].Replace("\\", "/")}}", "offset": 1000 },
                { "unitId": 3, "template": "{{templatePaths[2].Replace("\\", "/")}}", "offset": 2000 }
              ]
            }
            """;
            var settings = JsonDocument.Parse(settingsJson).RootElement;
            var time = TestTime.CreateProvider();
            var connector = OnRealTcp(server.Port, time);

            using var context = new TestConnectorContext(settings, time, new Dictionary<string, string>());
            var initRes = await connector.InitializeAsync(context, CancellationToken.None);
            initRes.IsSuccess.ShouldBeTrue();

            var snapshot = await connector.DescribeAsync(CancellationToken.None);
            snapshot.Devices.Count.ShouldBe(200);

            await connector.StartAsync(CancellationToken.None);
            for (var i = 0; i < 100 && context.Sink.Properties.Select(p => p.Device).Distinct().Count() < 200; i++)
            {
                time.Advance(TimeSpan.FromMilliseconds(500));
                await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, TestContext.Current.CancellationToken);
            }

            context.Sink.Properties.Select(p => p.Device).Distinct().Count().ShouldBe(200);

            var unit2Pt5 = context.Sink.Properties.First(p => p.Device.ServerNativeId == "unit-2" && p.Device.NativeId == "pt5");
            unit2Pt5.Value.AsDecimal().ShouldBe(2004m);

            context.Sink.Clear();

            server.HoldingRegisters[1004] = 9999; // unit-2 offset 1000 + address 4 (pt5)
            // Until the change itself arrives: a report of a poll that was under way at Clear() may come first.
            bool Changed() => context.Sink.Properties.Any(p =>
                p.Device.ServerNativeId == "unit-2" && p.Device.NativeId == "pt5" && p.Value.AsDecimal() == 9999m);
            for (var i = 0; i < 100 && !Changed(); i++)
            {
                time.Advance(TimeSpan.FromMilliseconds(500));
                await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, TestContext.Current.CancellationToken);
            }

            Changed().ShouldBeTrue();

            await connector.StopAsync(CancellationToken.None);
        }
        finally
        {
            foreach (var path in templatePaths)
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task MODB_I_003_ServerRestart_ReconnectAndRecovery()
    {
        var templatePath = WriteGeneratedTemplate("restart", 5);

        try
        {
            var server = new ModbusTestServer(prepare: s => SetRegisters(s, 100));
            var port = server.Port;
            var settingsJson = $$"""
            {
              "host": "127.0.0.1",
              "port": {{port}},
              "units": [ { "unitId": 1, "template": "{{templatePath.Replace("\\", "/")}}" } ]
            }
            """;
            var settings = JsonDocument.Parse(settingsJson).RootElement;
            var time = TestTime.CreateProvider();
            var connector = OnRealTcp(port, time);
            var logs = new TestLogCollector();

            using var context = new TestConnectorContext(settings, time, new Dictionary<string, string>(), new TestLoggerFactory(logs));
            await connector.InitializeAsync(context, CancellationToken.None);
            await connector.StartAsync(CancellationToken.None);

            await PollUntilAsync(time, () => context.Sink.Properties.Count >= 5);
            context.Sink.Properties.ShouldAllBe(p => p.Quality == Quality.Good);

            await server.DisposeAsync();

            // A poll the server had already answered may still report. Polls run one after the other, so once one has failed
            // since the server stopped, nothing read before the outage is left to come.
            var failedBefore = logs.WithEventId(UnitOffline).Count();
            await PollUntilAsync(time, () => logs.WithEventId(UnitOffline).Count() > failedBefore);
            var baseline = context.Sink.Properties.Count;

            // Outage: repeated reconnect attempts fail while the server is down; nothing
            // stale or incorrect is reported in the meantime.
            for (var i = 0; i < 10; i++)
            {
                time.Advance(TimeSpan.FromSeconds(2));
                await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, TestContext.Current.CancellationToken);
            }

            context.Sink.Properties.Count.ShouldBe(baseline);

            var newServer = new ModbusTestServer(port: port, prepare: s => SetRegisters(s, 900));

            // The five points of a poll are reported one by one: wait for all of them.
            await PollUntilAsync(time, () => context.Sink.Properties.Count >= baseline + 5);
            var recovered = context.Sink.Properties.Skip(baseline).ToList();
            recovered.ShouldAllBe(p => p.Quality == Quality.Good);
            recovered.Any(p => p.Value.AsDecimal() == 900m).ShouldBeTrue();

            await connector.StopAsync(CancellationToken.None);
            await newServer.DisposeAsync();
        }
        finally
        {
            if (File.Exists(templatePath)) File.Delete(templatePath);
        }

        static void SetRegisters(ModbusTestServer server, ushort first)
        {
            for (ushort i = 0; i < 5; i++) server.HoldingRegisters[i] = (ushort)(first + i);
        }
    }

    /// <summary>A connector whose polls follow the test's clock and whose requests, over real TCP, time out on the real clock.</summary>
    private static ModbusConnector OnRealTcp(int port, TimeProvider time) => new(new ModbusTcpClient("127.0.0.1", port), time);

    /// <summary>Lets the polling interval and the reconnect back-off elapse on the connector's clock until the condition holds.</summary>
    private static async Task PollUntilAsync(FakeTimeProvider time, Func<bool> condition)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (!condition())
        {
            TimeProvider.System.GetElapsedTime(started).ShouldBeLessThan(TimeSpan.FromSeconds(5), "condition not met in time");
            time.Advance(TimeSpan.FromSeconds(2));
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task MODB_I_006_Load_FiftyUnitsByHundredRegisters_NoBacklog()
    {
        const int unitCount = 50;
        const int registersPerUnit = 100;
        const int rounds = 3;
        var pollInterval = TimeSpan.FromSeconds(1);

        await using var server = new ModbusTestServer();
        for (byte unit = 1; unit <= unitCount; unit++)
        {
            var baseAddr = (unit - 1) * registersPerUnit;
            for (var i = 0; i < registersPerUnit; i++)
            {
                server.HoldingRegisters[baseAddr + i] = (ushort)((unit * 1000) + i);
            }
        }

        var client = new ModbusTcpClient("127.0.0.1", server.Port, maxInFlight: 4);
        await client.ConnectAsync(CancellationToken.None);

        for (var round = 0; round < rounds; round++)
        {
            var stopwatch = Stopwatch.StartNew();

            var tasks = new Task<ModbusPdu>[unitCount];
            for (byte unit = 1; unit <= unitCount; unit++)
            {
                var baseAddr = (ushort)((unit - 1) * registersPerUnit);
                var pdu = ModbusPdu.BuildReadRequest(FunctionCodes.ReadHoldingRegisters, baseAddr, registersPerUnit);
                tasks[unit - 1] = client.SendAsync(unit, pdu, CancellationToken.None);
            }

            var responses = await Task.WhenAll(tasks);
            stopwatch.Stop();

            (stopwatch.Elapsed < pollInterval).ShouldBeTrue(
                $"round {round} of {unitCount} units took {stopwatch.Elapsed}, over the {pollInterval} polling budget — backlog would build up");

            for (byte unit = 1; unit <= unitCount; unit++)
            {
                var data = responses[unit - 1].Data.Span.Slice(1);
                var first = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(0, 2));
                first.ShouldBe((ushort)(unit * 1000));
            }
        }

        server.RequestCount.ShouldBe(unitCount * rounds);

        await client.DisposeAsync();
    }

    private static string WriteGeneratedTemplate(string idPrefix, int pointCount)
    {
        var path = Path.Combine(Path.GetTempPath(), $"modbus-{idPrefix}-{Guid.NewGuid():N}.json");
        var json = $$"""
        {
          "id": "tpl-{{idPrefix}}",
          "name": { "en": "Generated Template" },
          "devices": [
            {
              "key": "pt{index}",
              "type": "generic.analog-input",
              "repeat": { "count": {{pointCount}} },
              "points": [
                { "property": "value", "table": "holding", "address": "{index-1}", "dataType": "uint16" }
              ]
            }
          ]
        }
        """;
        File.WriteAllText(path, json);
        return path;
    }
}
