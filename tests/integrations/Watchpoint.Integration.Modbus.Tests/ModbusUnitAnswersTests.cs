using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Modbus.Mapping;
using Watchpoint.Integration.Modbus.Protocol;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Integration.Testing.Logging;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Integration.Modbus.Tests;

/// <summary>What a unit refuses, pulses, and the templates of the package (C-MODBUS §5, §7.2, §7.4; #77).</summary>
public sealed class ModbusUnitAnswersTests : IAsyncDisposable
{
    private const string Output = "switchable.on";
    private readonly FakeTimeProvider _time = TestTime.CreateProvider();
    private readonly TestLogCollector _logs = new();
    private TestConnectorContext? _context;
    private ModbusConnector? _connector;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("generic-io-8di-8do", 16)]
    [InlineData("generic-analog-4ai", 4)]
    [InlineData("energy-meter-basic", 4)]
    public void MODB_U_042_The_templates_of_the_package_use_what_their_types_have(string name, int devices)
    {
        var types = Path.Combine(RepoRoot(), "types");
        var expanded = TemplateLoader.ExpandTemplate(TemplateLoader.ParseTemplate(TemplateLoader.ReadBuiltIn(name).ShouldNotBeNull()));
        expanded.Count.ShouldBe(devices);
        foreach (var (device, points) in expanded)
        {
            using var type = JsonDocument.Parse(File.ReadAllText(Path.Combine(types, "device-types", device.Type + ".json")));
            var capabilities = type.RootElement.GetProperty("capabilities").EnumerateArray().Select(c => c.GetProperty("id").GetString()!).ToList();
            points.ShouldNotBeEmpty();
            points.Where(p => !Has(p.Property, "properties")).ShouldBeEmpty();
            (device.Commands?.Keys ?? Enumerable.Empty<string>()).Where(c => !Has(c, "commands")).ShouldBeEmpty();

            bool Has(string path, string members)
            {
                var (capability, member) = (path.Split('.')[0], path.Split('.')[^1]);
                if (!capabilities.Contains(capability))
                {
                    return false;
                }

                using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(types, "capabilities", capability + ".json")));
                return document.RootElement.GetProperty(members).EnumerateArray().Any(m => m.GetProperty("id").GetString() == member);
            }
        }
    }

    [Fact]
    public async Task MODB_U_043_A_template_is_named_by_the_package_or_by_the_connection()
    {
        var file = Path.Combine(Path.GetTempPath(), $"modbus-name-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(file, TemplateLoader.ReadBuiltIn("generic-io-8di-8do")!, Ct);
        try
        {
            foreach (var wrong in new[] { file, file.Replace('\\', '/'), "../templates/generic-io-8di-8do.json", "templates/generic-io-8di-8do", "no-such-template", "" })
            {
                (await InitializeAsync(Units(502, wrong))).ShouldBeFalse(wrong);
            }
        }
        finally
        {
            File.Delete(file);
        }

        (await InitializeAsync(Units(502, "generic-io-8di-8do"))).ShouldBeTrue();
        (await InitializeAsync(Units(502, "generic-io-8di-8do.json"))).ShouldBeTrue();

        var own = Registers("own", 3);
        (await InitializeAsync(Units(502, "own", own))).ShouldBeTrue();
        (await _connector!.DescribeAsync(Ct)).Devices.Select(d => d.NativeId).ShouldBe(["r1", "r2", "r3"]);
        (await InitializeAsync(Units(502, "broken", JsonSerializer.SerializeToElement(new { id = "broken", name = new { en = "No devices" } })))).ShouldBeFalse();
    }

    [Fact]
    public async Task MODB_U_044_A_command_goes_to_the_address_of_its_own_device()
    {
        await using var server = new ModbusTestServer();
        await StartAsync(server.Port, "generic-io-8di-8do", offset: 100);

        (await RunAsync("do-5", "switchable.switchOn")).Outcome.ShouldBe(CommandOutcome.Succeeded);

        Enumerable.Range(0, 200).Where(i => server.Coils[i]).ShouldBe([104]);
        await UntilAsync(() => Last("do-5", Output)?.Value == WpValue.Bool(true), "the output is read where it was written");
    }

    [Fact]
    public async Task MODB_U_045_A_refused_address_takes_only_its_own_points_with_it_for_ten_minutes()
    {
        var asked = new ConcurrentQueue<(int First, int Quantity)>();
        var refuses = true;
        await using var server = new ModbusTestServer
        {
            Refuses = (_, first, quantity) =>
            {
                asked.Enqueue((first, quantity));
                return refuses && first <= 40 && first + quantity > 40 ? ModbusExceptionCodes.IllegalAddress : null;
            },
        };
        for (var i = 0; i < 64; i++)
        {
            server.HoldingRegisters[i] = (ushort)(1000 + i);
        }

        await StartAsync(server.Port, "own", own: Registers("own", 64));

        await UntilAsync(() => Last("r41", "measurement.value")?.Quality == Quality.Bad, "the refused one is bad");
        await UntilAsync(() => Enumerable.Range(1, 64).Where(i => i != 41).All(i => Last($"r{i}", "measurement.value") is { Quality: Quality.Good } p && p.Value == WpValue.Decimal(999 + i)),
            "all others are read");

        // Found by halves, one cut a round: 64 registers need seven refusals, not 64 requests at once.
        asked.Count(a => a.First <= 40 && a.First + a.Quantity > 40).ShouldBe(7);
        _logs.Entries.Count(e => e.EventId == 5210).ShouldBe(1);
        _logs.Entries.ShouldNotContain(e => e.EventId == 5202, "the unit is there");
        _context!.Health.Status.ShouldBe(Watchpoint.Integration.Abstractions.Context.ConnectionStatus.Degraded);

        // Not asked for meanwhile, and again after ten minutes.
        refuses = false;
        asked.Clear();
        await UntilAsync(() => asked.Count > 50, "it goes on");
        asked.ShouldNotContain(a => a.First <= 40 && a.First + a.Quantity > 40);
        _time.Advance(TimeSpan.FromMinutes(10));
        await UntilAsync(() => Last("r41", "measurement.value") is { Quality: Quality.Good }, "it is good again");
    }

    [Theory]
    [InlineData(0x06)]
    [InlineData(0x0B)]
    public async Task MODB_U_046_A_busy_unit_and_a_gateway_without_an_answer_are_asked_again_as_before(byte code)
    {
        var busy = true;
        var asked = 0;
        await using var server = new ModbusTestServer
        {
            Refuses = (_, _, quantity) =>
            {
                quantity.ShouldBe(8);
                Interlocked.Increment(ref asked);
                return busy ? code : null;
            },
        };
        await StartAsync(server.Port, "own", own: Registers("own", 8));
        await UntilAsync(() => Volatile.Read(ref asked) >= 4, "asked again");
        _context!.Sink.Properties.ShouldBeEmpty();

        busy = false;

        await UntilAsync(() => Last("r8", "measurement.value") is { Quality: Quality.Good }, "read at once when it answers");
        _logs.Entries.ShouldNotContain(e => e.EventId == 5210);
    }

    [Fact]
    public async Task MODB_U_047_Without_the_function_the_table_is_left_out_at_once()
    {
        var coils = 0;
        await using var server = new ModbusTestServer
        {
            Refuses = (function, _, _) => function == FunctionCodes.ReadCoils && Interlocked.Increment(ref coils) > 0 ? ModbusExceptionCodes.IllegalFunction : null,
        };
        server.DiscreteInputs[2] = true;
        await StartAsync(server.Port, "generic-io-8di-8do");

        await UntilAsync(() => Enumerable.Range(1, 8).All(i => Last($"do-{i}", Output)?.Quality == Quality.Bad), "no output can be read");
        await UntilAsync(() => Last("di-3", "binaryValue.value") is { Quality: Quality.Good } p && p.Value == WpValue.Bool(true), "the inputs are");
        Volatile.Read(ref coils).ShouldBe(1);
    }

    [Fact]
    public async Task MODB_U_048_A_pulse_lasts_as_long_as_the_command_says()
    {
        await using var server = new ModbusTestServer();
        await StartAsync(server.Port, "generic-io-8di-8do");

        var pulse = PulseAsync("do-3", TimeSpan.FromSeconds(20));
        await UntilAsync(() => server.Coils[2], "on", TimeSpan.Zero);
        var began = _time.GetUtcNow();
        await UntilAsync(() => pulse.IsCompleted, "the command ends with the pulse", TimeSpan.FromMilliseconds(500));
        (await pulse).Outcome.ShouldBe(CommandOutcome.Succeeded);
        server.Coils[2].ShouldBeFalse();
        (_time.GetUtcNow() - began).ShouldBeInRange(TimeSpan.FromSeconds(19), TimeSpan.FromSeconds(23));

        foreach (var length in new[] { TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(61) })
        {
            (await PulseAsync("do-3", length)).Outcome.ShouldBe(CommandOutcome.Failed);
            server.Coils[2].ShouldBeFalse();
        }
    }

    [Fact]
    public void MODB_U_052_The_time_of_the_command_covers_the_longest_pulse()
    {
        using var capability = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "types", "capabilities", "pulse.json")));
        var command = capability.RootElement.GetProperty("commands")[0];
        var longest = System.Xml.XmlConvert.ToTimeSpan(command.GetProperty("parameters").GetProperty("properties").GetProperty("duration").GetProperty("maximum").GetString()!);

        System.Xml.XmlConvert.ToTimeSpan(command.GetProperty("timeout").GetString()!).ShouldBeGreaterThanOrEqualTo(longest + TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task MODB_U_049_The_output_goes_back_after_a_link_that_was_lost_during_the_pulse()
    {
        var server = new ModbusTestServer();
        await StartAsync(server.Port, "generic-io-8di-8do");
        var pulse = PulseAsync("do-3", TimeSpan.FromSeconds(5));
        await UntilAsync(() => server.Coils[2], "on", TimeSpan.Zero);

        await server.DisposeAsync();
        await UntilAsync(() => pulse.IsCompleted, "the command ends");
        (await pulse).Outcome.ShouldBe(CommandOutcome.Failed);

        // The module kept its output on.
        await using var back = new ModbusTestServer(port: server.Port, prepare: s => s.Coils[2] = true);
        await UntilAsync(() => !back.Coils[2], "the output goes back");
    }

    [Fact]
    public async Task MODB_U_050_The_output_goes_back_when_the_connection_stops_during_the_pulse()
    {
        await using var server = new ModbusTestServer();
        await StartAsync(server.Port, "generic-io-8di-8do");
        using var given = new CancellationTokenSource();
        var pulse = PulseAsync("do-3", TimeSpan.FromSeconds(50), given.Token);
        await UntilAsync(() => server.Coils[2], "on", TimeSpan.Zero);

        await given.CancelAsync();
        (await pulse).Outcome.ShouldBe(CommandOutcome.Failed);
        server.Coils[2].ShouldBeTrue("the command was given up, the pulse is not over");
        await _connector!.StopAsync(Ct);

        server.Coils[2].ShouldBeFalse();
    }

    [Fact]
    public async Task MODB_U_051_A_newer_command_counts_and_not_the_end_of_an_earlier_pulse()
    {
        await using var server = new ModbusTestServer();
        await StartAsync(server.Port, "generic-io-8di-8do");
        var pulse = PulseAsync("do-3", TimeSpan.FromSeconds(5));
        await UntilAsync(() => server.Coils[2], "on", TimeSpan.Zero);

        (await RunAsync("do-3", "switchable.switchOn")).Outcome.ShouldBe(CommandOutcome.Succeeded);
        await UntilAsync(() => pulse.IsCompleted, "the pulse is over");

        (await pulse).Outcome.ShouldBe(CommandOutcome.Succeeded);
        server.Coils[2].ShouldBeTrue();
    }

    private static JsonElement Registers(string id, int count) => JsonSerializer.SerializeToElement(new
    {
        id,
        name = new { en = "Registers" },
        devices = new[]
        {
            new
            {
                key = "r{index}", type = "generic.analog-input", repeat = new { count, step = 1 },
                points = new[] { new { property = "measurement.value", table = "holding", address = "{index - 1}", dataType = "uint16" } },
            },
        },
    });

    private static JsonElement Units(int port, string template, JsonElement? own = null, int offset = 0) => JsonSerializer.SerializeToElement(new
    {
        host = "127.0.0.1",
        port,
        templates = own is { } document ? new[] { document } : [],
        units = new[] { new { unitId = 1, template, offset } },
    });

    private static string RepoRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "global.json")))
        {
            folder = folder.Parent ?? throw new InvalidOperationException("No repository root.");
        }

        return folder.FullName;
    }

    private async Task<bool> InitializeAsync(JsonElement settings)
    {
        await CloseAsync();
        _context = new TestConnectorContext(settings, _time, new Dictionary<string, string>(), new TestLoggerFactory(_logs));
        _connector = new ModbusConnector();
        return (await _connector.InitializeAsync(_context, Ct)).IsSuccess;
    }

    private async Task StartAsync(int port, string template, JsonElement? own = null, int offset = 0)
    {
        (await InitializeAsync(Units(port, template, own, offset))).ShouldBeTrue();
        await _connector!.StartAsync(Ct);
    }

    private RecordedProperty? Last(string device, string property) =>
        _context!.Sink.Properties.LastOrDefault(p => p.Device.NativeId == device && p.PropertyPath == property);

    private Task<ConnectorCommandResult> PulseAsync(string device, TimeSpan length, CancellationToken? ct = null) =>
        RunAsync(device, "pulse.pulse", new Dictionary<string, WpValue> { ["duration"] = WpValue.Duration(length) }, ct);

    private Task<ConnectorCommandResult> RunAsync(string device, string command, Dictionary<string, WpValue>? args = null, CancellationToken? ct = null)
    {
        var target = new DeviceHandle(new DeviceKey("unit-1", device), "generic.binary-output", "1.0.0", new Dictionary<string, WpValue>(), []);
        return _connector!.ExecuteAsync(new ConnectorCommand(Guid.NewGuid(), target, command, args ?? [], _time.GetUtcNow().AddMinutes(2), 1, CommandPriority.Normal), ct ?? Ct).AsTask();
    }

    /// <summary>Lets the connector's clock run until something holds.</summary>
    private Task UntilAsync(Func<bool> condition, string because, TimeSpan? step = null) => Eventually.UntilAsync(
        () =>
        {
            _time.Advance(step ?? TimeSpan.FromMilliseconds(600));
            return condition();
        },
        because: because,
        ct: Ct);

    private async Task CloseAsync()
    {
        if (_connector is not null)
        {
            await _connector.DisposeAsync();
            _connector = null;
        }

        _context?.Dispose();
        _context = null;
    }

    public async ValueTask DisposeAsync() => await CloseAsync();
}
