using System.Text.Json;
using Shouldly;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Kernel.Testing;
using Watchpoint.Testing.Async;
using Watchpoint.Wptypes;
using Xunit;

namespace Watchpoint.Integration.Modbus.Tests;

public sealed class ModbusConnectorUnitTests
{
    [Fact]
    public async Task MODB_U_029_Connector_DiscoveryAndPoll()
    {
        var tempTemplatePath = Path.Combine(Path.GetTempPath(), $"modbus-test-{Guid.NewGuid():N}.json");
        var templateContent = """
        {
          "id": "tpl-test",
          "name": { "en": "Test Template" },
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
            await using var server = new ModbusTestServer();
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
            var connector = new ModbusConnector { ReadTemplate = File.ReadAllText };

            using var context = new TestConnectorContext(settings, time, new Dictionary<string, string>());
            var initRes = await connector.InitializeAsync(context, CancellationToken.None);
            initRes.IsSuccess.ShouldBeTrue();

            var snapshot = await connector.DescribeAsync(CancellationToken.None);
            snapshot.Servers.Count.ShouldBe(2);
            snapshot.Devices.Count.ShouldBe(1);
            snapshot.Devices[0].NativeId.ShouldBe("door-1");

            await connector.StartAsync(CancellationToken.None);
            for (var i = 0; i < 50 && context.Sink.Properties.Count == 0; i++)
            {
                time.Advance(TimeSpan.FromMilliseconds(100));
                await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, TestContext.Current.CancellationToken);
            }

            context.Sink.Properties.Count.ShouldBeGreaterThan(0);

            await connector.StopAsync(CancellationToken.None);
        }
        finally
        {
            if (File.Exists(tempTemplatePath)) File.Delete(tempTemplatePath);
        }
    }

    [Fact]
    public void MODB_U_030_Package_WptypesValidate()
    {
        var repoRoot = FindRepoRoot();
        var pkgPath = Path.Combine(repoRoot, "src", "integrations", "Watchpoint.Integration.Modbus");
        var typesPath = Path.Combine(repoRoot, "types");
        var asmPath = typeof(ModbusConnector).Assembly.Location;

        var stagedDir = PackageStager.Stage(pkgPath, asmPath);
        try
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exitCode = WptypesCli.Run(["validate", stagedDir, "--with", typesPath, "--strict-i18n"], output, error);
            exitCode.ShouldBe(WptypesCli.Ok, output.ToString() + error.ToString());
        }
        finally
        {
            Directory.Delete(stagedDir, true);
        }
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "global.json")))
        {
            dir = Path.GetDirectoryName(dir);
        }
        return dir ?? throw new InvalidOperationException("Could not find repository root.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MODB_U_033_Units_that_answer_leave_no_silence_units_that_do_not_do(bool answers)
    {
        var ct = TestContext.Current.CancellationToken;
        var template = Path.Combine(Path.GetTempPath(), $"modbus-test-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(template, """
            { "id": "tpl-test", "name": { "en": "Test" }, "devices": [ { "key": "door-1", "type": "ac.door", "points": [ { "property": "state", "table": "coil", "address": 0, "dataType": "bit" } ] } ] }
            """, ct);
        try
        {
            await using var server = new ModbusTestServer { InjectedDelay = answers ? TimeSpan.Zero : TimeSpan.FromDays(1) };
            var settings = JsonSerializer.SerializeToElement(new
            {
                host = "127.0.0.1",
                port = server.Port,
                units = new[] { new { unitId = 1, template = template.Replace("\\", "/", StringComparison.Ordinal) } },
            });
            var time = TestTime.CreateProvider();
            using var context = new TestConnectorContext(settings, time, new Dictionary<string, string>());
            await using var connector = new ModbusConnector { ReadTemplate = File.ReadAllText };
            (await connector.InitializeAsync(context, ct)).IsSuccess.ShouldBeTrue();
            await connector.StartAsync(ct);
            int Connected() => context.Health.History.Count(r => r.Status == Watchpoint.Integration.Abstractions.Context.ConnectionStatus.Connected);
            await Eventually.UntilAsync(() => Connected() == 1, because: "connected", ct: ct);

            if (answers)
            {
                await Eventually.UntilAsync(() =>
                {
                    time.Advance(TimeSpan.FromSeconds(30));
                    return Connected() >= 5;
                }, because: "signs of life", ct: ct);
                return;
            }

            await Eventually.UntilAsync(() =>
            {
                time.Advance(TimeSpan.FromSeconds(30));
                return server.RequestCount >= 1;
            }, because: "asked", ct: ct);
            for (var i = 0; i < 80; i++)
            {
                time.Advance(TimeSpan.FromSeconds(30));
                await Task.Delay(TimeSpan.FromMilliseconds(5), TimeProvider.System, ct);
            }

            Connected().ShouldBe(1, "nobody answered");
        }
        finally
        {
            File.Delete(template);
        }
    }
}
