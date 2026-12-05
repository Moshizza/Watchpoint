using System.Text.Json;
using Shouldly;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Integration.Ping.Tests;

public sealed class PingSettingsTests
{
    private static IReadOnlyList<FieldError> Errors(object settings)
    {
        var result = PingSettingsParser.Parse(PingHarness.Settings(settings));
        result.IsSuccess.ShouldBeFalse();
        return result.Error.FieldErrors;
    }

    private static PingSettings Valid(object settings)
    {
        var result = PingSettingsParser.Parse(PingHarness.Settings(settings));
        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? string.Empty : string.Join("; ", result.Error.FieldErrors.Select(f => f.Path + " " + f.Code.Value)));
        return result.Value;
    }

    [Fact]
    public void PING_U_001_Settings_validation_errors_carry_paths()
    {
        var errors = Errors(new
        {
            defaults = new { interval = "PT10S", timeout = "PT10S" },
            targets = new object[]
            {
                new { id = "a", address = "10.0.0.1" },
                new { id = "a", address = "10.0.0.2" },
                new { id = "b", address = "10.0.0.3", parent = "missing" },
                new { id = "c", address = "10.0.0.4", parent = "d" },
                new { id = "d", address = "10.0.0.5", parent = "c" },
                new { id = "e", kind = "tcp", address = "10.0.0.6" },
                new { id = "f", kind = "http", address = "http://example.test/", http = new { contentMatch = "([" } },
                new { id = "g", kind = "http", address = "https://example.test/", http = new { expectedStatus = "2xx" } },
                new { id = "h", address = "10.0.0.7", interval = "PT5S", timeout = "PT6S" },
            },
        });

        var byPath = errors.Select(e => (e.Path, e.Code.Value)).ToList();
        byPath.ShouldContain(("/defaults/timeout", PingSettingsParser.TimeoutNotBelowIntervalCode));
        byPath.ShouldContain(("/targets/1/id", CommonErrorCodes.ValueDuplicate.Value));
        byPath.ShouldContain(("/targets/2/parent", PingSettingsParser.ParentUnknownCode));
        byPath.ShouldContain(e => e.Value == PingSettingsParser.ParentCycleCode && (e.Path == "/targets/3/parent" || e.Path == "/targets/4/parent"));
        byPath.ShouldContain(("/targets/5/port", CommonErrorCodes.ValueRequired.Value));
        byPath.ShouldContain(("/targets/6/http/contentMatch", PingSettingsParser.InvalidRegexCode));
        byPath.ShouldContain(("/targets/6/address", PingSettingsParser.HttpNotAllowedCode));
        byPath.ShouldContain(("/targets/7/http/expectedStatus", PingSettingsParser.InvalidStatusCode));
        byPath.ShouldContain(("/targets/8/timeout", PingSettingsParser.TimeoutNotBelowIntervalCode));
    }

    [Fact]
    public void PING_U_001_Defaults_apply_and_targets_override_them()
    {
        var settings = Valid(new
        {
            defaults = new { interval = "PT1M", samples = 5 },
            targets = new object[]
            {
                new { id = "sw-1", address = "10.0.0.1" },
                new { id = "web", kind = "http", address = "https://example.test/health", interval = "PT10S", http = new { method = "HEAD", tls = new { mode = "pin", pinSha256 = "abc" } } },
            },
        });

        settings.MaxConcurrency.ShouldBe(64);
        var sw = settings.Targets[0];
        (sw.Name, sw.Interval, sw.Timeout, sw.Samples, sw.DownAfter, sw.UpAfter).ShouldBe(("sw-1", TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(2), 5, 3, 2));
        (sw.DegradedRtt, sw.DegradedLoss).ShouldBe((TimeSpan.FromMilliseconds(200), 20d));
        var web = settings.Targets[1];
        web.Interval.ShouldBe(TimeSpan.FromSeconds(10));
        web.Http!.Method.ShouldBe("HEAD");
        (web.Http.Tls, web.Http.PinSha256, web.Http.CertificateWarningDays).ShouldBe((TlsMode.Pin, "abc", 30));
    }

    [Fact]
    public void PING_U_002_Inventory_has_types_by_kind_attributes_and_dependsOn()
    {
        var settings = Valid(new
        {
            targets = new object[]
            {
                new { id = "sw-1", name = "Core switch", address = "10.0.0.1" },
                new { id = "nvr", kind = "tcp", address = "10.0.0.2", port = 554, parent = "sw-1" },
                new { id = "web", kind = "http", address = "https://example.test/" },
            },
        });

        var snapshot = PingConnector.Describe(settings);

        snapshot.IsComplete.ShouldBeTrue();
        snapshot.Validate().IsSuccess.ShouldBeTrue();
        snapshot.Servers.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            s => s.NativeId.ShouldBe(PingConnector.ServerNativeId),
            s => s.TypeId.ShouldBe("ping.server"));
        snapshot.Devices.Select(d => (d.NativeId, d.TypeId, d.VendorName, d.ParentNativeId)).ShouldBe(
        [
            ("sw-1", "net.host", "Core switch", null),
            ("nvr", "net.tcp-service", "nvr", null),
            ("web", "net.http-endpoint", "web", null),
        ]);
        var nvr = snapshot.Devices[1].VendorAttributes;
        nvr["address"].ShouldBe(WpValue.String("10.0.0.2"));
        nvr["port"].ShouldBe(WpValue.Int(554));
        nvr["kind"].ShouldBe(WpValue.String("tcp"));
        nvr["dependsOn"].ShouldBe(WpValue.String("sw-1"));
        snapshot.Devices[0].VendorAttributes.ContainsKey("dependsOn").ShouldBeFalse();
    }

    [Fact]
    public async Task PING_U_003_Inventory_change_is_reported_on_settings_change()
    {
        var before = new { targets = new object[] { new { id = "a", address = "10.0.0.1" } } };
        var after = new { targets = new object[] { new { id = "a", address = "10.0.0.1" }, new { id = "b", address = "10.0.0.2" } } };
        var previousHash = PingConnector.InventoryHash(PingSettingsParser.Parse(PingHarness.Settings(before)).Value);

        await using (var same = await PingHarness.CreateAsync(before, previousHash))
        {
            await same.StartAsync();
            same.Context.Sink.InventoryChanges.ShouldBeEmpty();
        }

        await using var changed = await PingHarness.CreateAsync(after, previousHash);
        await changed.StartAsync();

        var snapshot = changed.Context.Sink.InventoryChanges.ShouldHaveSingleItem();
        snapshot.IsComplete.ShouldBeTrue();
        snapshot.Devices.Select(d => d.NativeId).ShouldBe(["a", "b"]);
        var stored = await changed.Context.Store.GetAsync(PingConnector.InventoryHashKey, CancellationToken.None);
        System.Text.Encoding.UTF8.GetString(stored!).ShouldBe(PingConnector.InventoryHash(changed.Connector.Settings));
    }

    [Theory]
    [InlineData("200-399", 200, true)]
    [InlineData("200-399", 399, true)]
    [InlineData("200-399", 404, false)]
    [InlineData("200,204", 204, true)]
    [InlineData("200,204", 201, false)]
    [InlineData("200-299, 304", 304, true)]
    public void PING_U_009_Expected_status_ranges_and_lists(string text, int status, bool expected)
    {
        var ranges = PingSettingsParser.ParseExpectedStatus(text).ShouldNotBeNull();
        ranges.Any(r => r.Contains(status)).ShouldBe(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("2xx")]
    [InlineData("399-200")]
    [InlineData("99")]
    [InlineData("200-600")]
    [InlineData("200,,204")]
    public void PING_U_009_Invalid_expected_status_is_rejected(string text) =>
        PingSettingsParser.ParseExpectedStatus(text).ShouldBeNull();

    [Fact]
    public void PING_U_001_Settings_parse_from_the_json_document_of_the_wizard()
    {
        using var doc = JsonDocument.Parse("""{"maxConcurrency": 8, "targets": [{"id": "x", "kind": "tcp", "address": "::1", "port": 22}]}""");
        var settings = Valid(doc.RootElement);
        settings.MaxConcurrency.ShouldBe(8);
        settings.Targets.ShouldHaveSingleItem().Port.ShouldBe(22);
    }
}
