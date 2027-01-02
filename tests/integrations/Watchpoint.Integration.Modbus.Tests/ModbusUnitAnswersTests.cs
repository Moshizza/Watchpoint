using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Modbus.Engine;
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
    private static readonly JsonSerializerOptions _withoutNulls = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MODB_U_053_The_output_goes_back_when_a_later_step_of_the_pulse_is_refused(bool verify)
    {
        // The module has no function to read coils, or it refuses the second write.
        await using var server = new ModbusTestServer
        {
            Refuses = (function, first, _) => verify && function == FunctionCodes.ReadCoils ? ModbusExceptionCodes.IllegalFunction
                : !verify && function == FunctionCodes.WriteSingleCoil && first == 1 ? ModbusExceptionCodes.IllegalAddress : null,
        };
        object[] on = [new { table = "coil", address = 0, value = true }, .. verify ? Array.Empty<object>() : [new { table = "coil", address = 1, value = true }]];
        await StartAsync(server.Port, "own", own: Commands(new Dictionary<string, object>
        {
            ["pulse.pulse"] = new
            {
                write = on,
                pulse = new { thenAfter = "{duration}", thenWrite = new[] { new { table = "coil", address = 0, value = false } } },
                verify = verify ? new { table = "coil", address = 0, expected = true } : null,
            },
        }));

        var pulse = await PulseAsync("out", TimeSpan.FromSeconds(5));

        pulse.Failure.ShouldBe(FailureCategory.RefusedBySystem);
        server.Coils[0].ShouldBeTrue("the first write was done");
        await UntilAsync(() => !server.Coils[0], "it goes back when it is due");
    }

    [Fact]
    public async Task MODB_U_054_A_command_goes_to_the_unit_of_its_device()
    {
        await using var server = new ModbusTestServer();
        (await InitializeAsync(Settings(server.Port, [], new { unitId = 1, template = "generic-io-8di-8do" }, new { unitId = 2, template = "generic-io-8di-8do", offset = 100 }))).ShouldBeTrue();
        await _connector!.StartAsync(Ct);

        (await RunAsync("do-3", "switchable.switchOn", unit: "unit-2")).Outcome.ShouldBe(CommandOutcome.Succeeded);

        Enumerable.Range(0, 200).Where(i => server.Coils[i]).ShouldBe([102]);
    }

    [Theory]
    [InlineData("point", "4O", 0, "4O")]
    [InlineData("point", "4{index}", 0, "4{index}")]
    [InlineData("point", "{index + }", 0, "{index + }")]
    [InlineData("point", "{index / 0}", 0, "{index / 0}")]
    [InlineData("point", "{indexes}", 0, "{indexes}")]
    [InlineData("point", "{99999999999 * 99999999999}", 0, "99999999999")]
    [InlineData("point", "1.5", 0, "1.5")]
    [InlineData("point", "", 0, "\"\"")]
    [InlineData("point", "{index - 2}", 0, "-1")]
    [InlineData("point", "5", -6, "-1")]
    [InlineData("point", "65536", 0, "65536")]
    [InlineData("point", "65000", 536, "65536")]
    [InlineData("point", "5", int.MaxValue, "2147483652")]
    [InlineData("point", "30001", 0, "Input")]
    [InlineData("last", "65535", 0, "65535")]
    [InlineData("write", "x", 0, "x")]
    [InlineData("write", "65535", 1, "65536")]
    [InlineData("thenWrite", "x", 0, "x")]
    [InlineData("thenWrite", "65536", 0, "65536")]
    [InlineData("verify", "x", 0, "x")]
    [InlineData("verify", "-1", 0, "-1")]
    public async Task MODB_U_055_An_address_that_is_none_refuses_the_settings_at_the_unit(string where, string address, int offset, string named)
    {
        string At(string place) => where == place ? address : "3";
        var own = JsonSerializer.SerializeToElement(new
        {
            id = "own",
            name = new { en = "Own" },
            devices = new[]
            {
                new
                {
                    key = "out", type = "generic.binary-output",
                    points = new[]
                    {
                        new { property = "a.b", table = "holding", address = At("point"), dataType = "uint16" },
                        new { property = "a.c", table = "holding", address = At("last"), dataType = "float32" },
                    },
                    commands = new Dictionary<string, object>
                    {
                        ["pulse.pulse"] = new
                        {
                            write = new[] { new { table = "coil", address = At("write"), value = true } },
                            pulse = new { thenAfterMs = 1000, thenWrite = new[] { new { table = "coil", address = At("thenWrite"), value = false } } },
                            verify = new { table = "coil", address = At("verify"), expected = true },
                        },
                    },
                },
            },
        });

        var error = await RefusedAsync(Settings(502, [own], new { unitId = 1, template = "generic-analog-4ai" }, new { unitId = 2, template = "own", offset }));

        error.ShouldContain("/units/1/template");
        error.ShouldContain("\"out\"", customMessage: "the device is named");
        error.ShouldContain(named);
    }

    [Theory]
    [InlineData("holding", 65535, 0, "uint16", 65535)]
    [InlineData("holding", 65534, 0, "float32", 65534)]
    [InlineData("holding", 465536, 0, "uint16", 65535)]
    [InlineData("holding", 100, -100, "uint16", 0)]
    [InlineData("coil", 10005, 0, "bit", 10005)]
    [InlineData("discreteInput", 10005, 1, "bit", 5)]
    public void MODB_U_056_The_first_and_the_last_address_can_be_used(string table, int address, int offset, string dataType, int expected)
    {
        var template = TemplateLoader.ParseTemplate(JsonSerializer.Serialize(new
        {
            id = "own",
            devices = new[] { new { key = "d", type = "t", points = new[] { new { property = "a.b", table, address, dataType } } } },
        }));

        var point = TemplateLoader.ExpandTemplate(template, offset).Single().Points.Single();
        point.Address.ShouldBe((ushort)expected);
        point.Table.ToString().ShouldBe(table, StringCompareShould.IgnoreCase);
        var block = ReadPlanner.PlanReads([point]).Single();
        (block.StartingAddress, (int)block.Quantity).ShouldBe(((ushort)expected, point.Length));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MODB_U_057_A_unit_that_refused_everything_while_it_started_is_read_in_blocks_again(bool toTheEnd)
    {
        var asked = new ConcurrentQueue<int>();
        var refuses = true;
        await using var server = new ModbusTestServer
        {
            Refuses = (_, _, quantity) =>
            {
                asked.Enqueue(quantity);
                return refuses ? ModbusExceptionCodes.IllegalAddress : null;
            },
        };
        await StartAsync(server.Port, "own", own: Registers("own", 120));
        // To the end, until every address is alone and left out; or in the middle of the search.
        await UntilAsync(() => !toTheEnd ? asked.Any(q => q < 120) : Enumerable.Range(1, 120).All(i => Last($"r{i}", "measurement.value")?.Quality == Quality.Bad),
            "it refuses");
        asked.First().ShouldBe(120);
        refuses = false;
        if (!toTheEnd)
        {
            // A refusal that is still on its way would begin its ten minutes after the clock went on.
            await UntilAsync(() => Enumerable.Range(1, 120).All(i => Last($"r{i}", "measurement.value")?.Quality == Quality.Good), "the parts are good");
            asked.Last().ShouldBeLessThan(120);
        }

        _time.Advance(TimeSpan.FromMinutes(11));
        await UntilAsync(() => Enumerable.Range(1, 120).All(i => Last($"r{i}", "measurement.value")?.Quality == Quality.Good), "all are good again");
        await UntilAsync(() => asked.Last() == 120, "one request again");
        asked.Clear();
        await UntilAsync(() => asked.Count >= 5, "it goes on");
        asked.ShouldAllBe(q => q == 120);
    }

    [Fact]
    public async Task MODB_U_058_A_unit_that_gives_few_registers_at_once_is_asked_for_more_once_in_ten_minutes()
    {
        var asked = new ConcurrentQueue<int>();
        await using var server = new ModbusTestServer
        {
            Refuses = (_, _, quantity) =>
            {
                asked.Enqueue(quantity);
                return quantity > 16 ? ModbusExceptionCodes.IllegalValue : null;
            },
        };
        await StartAsync(server.Port, "own", own: Registers("own", 64));
        await UntilAsync(() => Enumerable.Range(1, 64).All(i => Last($"r{i}", "measurement.value")?.Quality == Quality.Good), "all are read");
        asked.Count(q => q > 16).ShouldBe(3);

        asked.Clear();
        _time.Advance(TimeSpan.FromMinutes(11));
        await UntilAsync(() => asked.Count >= 20, "it goes on");

        asked.Count(q => q > 16).ShouldBe(1, "the old parts are known and not searched again");
        _logs.Entries.ShouldNotContain(e => e.EventId == 5210);
    }

    [Fact]
    public async Task MODB_U_059_Too_many_devices_double_names_and_what_cannot_be_written_refuse_the_settings()
    {
        (await RefusedAsync(Settings(502, [Registers("own", int.MaxValue)], new { unitId = 1, template = "own" }))).ShouldContain("10000");
        (await RefusedAsync(Settings(502, [Registers("own", 0)], new { unitId = 1, template = "own" }))).ShouldContain("repeat count");
        (await InitializeAsync(Settings(502, [Registers("own", 6000)], new { unitId = 1, template = "own" }, new { unitId = 2, template = "own" }))).ShouldBeTrue();

        // Two parts of one unit count together.
        (await RefusedAsync(Settings(502, [Registers("own", 6000)], new { unitId = 1, template = "own" }, new { unitId = 1, template = "own", prefix = "b-" })))
            .ShouldContain("10000");

        (await RefusedAsync(Settings(502, [Registers("own", 1), Registers("own", 2)], new { unitId = 1, template = "own" }))).ShouldContain("/templates/1/id");
        (await RefusedAsync(Settings(502, [Registers("own", 1)], new { unitId = 1, template = "own" }, new { unitId = 1, template = "own", offset = 5 })))
            .ShouldContain("/units/1/template");
        var input = Commands(new Dictionary<string, object> { ["switchable.switchOn"] = new { write = new[] { new { table = "input", address = 1, value = 1 } } } });
        (await RefusedAsync(Settings(502, [input], new { unitId = 1, template = "own" }))).ShouldContain("coil or holding");
        (await RefusedAsync(Settings(502, [], new { unitId = 257, template = "generic-io-8di-8do" }))).ShouldContain("/units/0/unitId");
    }

    [Theory]
    [InlineData("coil", "1")]
    [InlineData("coil", "0")]
    [InlineData("coil", "\"true\"")]
    [InlineData("coil", "null")]
    [InlineData("holding", "65536")]
    [InlineData("holding", "-32769")]
    [InlineData("holding", "1.5")]
    [InlineData("holding", "true")]
    [InlineData("holding", "\"{value}\"")]
    public async Task MODB_U_060_A_value_that_would_be_taken_for_another_refuses_the_settings(string table, string value)
    {
        using var written = JsonDocument.Parse(value);
        object[] wrong = [new { table, address = 1, value = written.RootElement }];
        object[] right = [new { table = "coil", address = 1, value = true }];
        foreach (var command in new object[]
        {
            new { write = wrong },
            new { write = right, pulse = new { thenAfterMs = 1000, thenWrite = wrong } },
        })
        {
            var error = await RefusedAsync(Settings(502, [Commands(new Dictionary<string, object> { ["pulse.pulse"] = command })], new { unitId = 1, template = "own" }));
            error.ShouldContain("/units/0/template");
            error.ShouldContain("\"out\"", customMessage: "the device is named");
        }

        var expected = new { write = right, verify = new { table = "coil", address = 1, expected = 1 } };
        (await RefusedAsync(Settings(502, [Commands(new Dictionary<string, object> { ["pulse.pulse"] = expected })], new { unitId = 1, template = "own" }))).ShouldContain("expected value");
    }

    [Theory]
    [InlineData(65535, 65535)]
    [InlineData(0, 0)]
    [InlineData(-1, 65535)]
    public async Task MODB_U_061_A_register_takes_every_value_of_16_bits(int value, int expected)
    {
        await using var server = new ModbusTestServer();
        server.HoldingRegisters[1] = 7;
        await StartAsync(server.Port, "own", own: Commands(new Dictionary<string, object> { ["switchable.switchOn"] = new { write = new[] { new { table = "holding", address = 1, value } } } }));

        (await RunAsync("out", "switchable.switchOn")).Outcome.ShouldBe(CommandOutcome.Succeeded);

        server.HoldingRegisters[1].ShouldBe((ushort)expected);
    }

    [Fact]
    public async Task MODB_U_062_An_unknown_data_type_refuses_the_settings()
    {
        var own = JsonSerializer.SerializeToElement(new
        {
            id = "own",
            devices = new[] { new { key = "d", type = "t", points = new[] { new { property = "a.b", table = "holding", address = 1, dataType = "flaot32" } } } },
        });

        var error = await RefusedAsync(Settings(502, [own], new { unitId = 1, template = "own" }));
        error.ShouldContain("/units/0/template");
        error.ShouldContain("flaot32");
        error.ShouldContain("\"d\"");
    }

    private static JsonElement Commands(Dictionary<string, object> commands) => JsonSerializer.SerializeToElement(new
    {
        id = "own",
        name = new { en = "Output" },
        devices = new[] { new { key = "out", type = "generic.binary-output", points = Array.Empty<object>(), commands } },
    }, _withoutNulls);

    private static JsonElement Settings(int port, JsonElement[] templates, params object[] units) =>
        JsonSerializer.SerializeToElement(new { host = "127.0.0.1", port, templates, units });

    private async Task<string> RefusedAsync(JsonElement settings)
    {
        await CloseAsync();
        _context = new TestConnectorContext(settings, _time, new Dictionary<string, string>(), new TestLoggerFactory(_logs));
        _connector = new ModbusConnector();
        var result = await _connector.InitializeAsync(_context, Ct);
        result.IsSuccess.ShouldBeFalse();
        return string.Join('\n', result.Error.FieldErrors.Select(e => $"{e.Path} {e.Code.Value} {string.Join(' ', e.Args.Values)}"));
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

    private Task<ConnectorCommandResult> RunAsync(string device, string command, Dictionary<string, WpValue>? args = null, CancellationToken? ct = null, string unit = "unit-1")
    {
        var target = new DeviceHandle(new DeviceKey(unit, device), "generic.binary-output", "1.0.0", new Dictionary<string, WpValue>(), []);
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
