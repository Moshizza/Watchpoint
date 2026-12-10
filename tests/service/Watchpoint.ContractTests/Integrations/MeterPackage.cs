using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Documents;
using Xunit;

namespace Watchpoint.ContractTests.Integrations;

/// <summary>
/// A test package (<c>vendor.meter</c>) defining one device type, <c>vendor.meter.sensor</c> (an analog input), at a
/// chosen version, installed through IRT's package catalogue so that IRT registers its types with MOD.
/// </summary>
internal static class MeterPackage
{
    public const string Id = "vendor.meter";
    public const string SensorType = "vendor.meter.sensor";

    /// <summary>A device type whose only property, <c>vendor.meterPulse.state</c>, is stale after 2 s without news.</summary>
    public const string PulseType = "vendor.meter.pulse";

    public const string PulseCapability = "vendor.meterPulse";

    /// <summary>Builds the package; <paramref name="sensorTypeDocument"/> replaces the valid sensor type when given.</summary>
    public static TestPackage Package(string version, string sensorVersion, string? sensorTypeDocument = null, bool pulse = false)
    {
        var package = new TestPackage(Id, version).WithConnector();
        package.WithFile($"types/{SensorType}.json", sensorTypeDocument ?? SensorDocument(sensorVersion));
        package.WithManifest(m => m["types"]!.AsArray().Add((JsonNode)$"types/{SensorType}.json"));
        if (pulse)
        {
            package.WithFile($"capabilities/{PulseCapability}.json", PulseCapabilityDocument);
            package.WithFile($"types/{PulseType}.json", PulseDocument);
            package.WithManifest(m =>
            {
                m["types"]!.AsArray().Add((JsonNode)$"types/{PulseType}.json");
                m["capabilities"]!.AsArray().Add((JsonNode)$"capabilities/{PulseCapability}.json");
            });
        }

        foreach (var culture in new[] { "en", "fr", "ar" })
        {
            package.WithFile($"i18n/{culture}.json", new JsonObject
            {
                ["packages"] = new JsonObject { ["vendor"] = new JsonObject { ["meter"] = new JsonObject { ["name"] = "Meter" } } },
                ["types"] = new JsonObject
                {
                    ["vendor"] = new JsonObject
                    {
                        ["meter"] = new JsonObject
                        {
                            ["server"] = new JsonObject { ["name"] = "Meter server", ["description"] = "Test server" },
                            ["sensor"] = new JsonObject { ["name"] = "Meter sensor", ["description"] = "Test sensor" },
                            ["pulse"] = new JsonObject { ["name"] = "Meter pulse", ["description"] = "Test pulse" },
                        },
                    },
                },
                ["capabilities"] = new JsonObject
                {
                    ["vendor"] = new JsonObject
                    {
                        ["meterPulse"] = new JsonObject
                        {
                            ["name"] = "Pulse",
                            ["description"] = "A signal that must keep coming",
                            ["properties"] = new JsonObject
                            {
                                ["state"] = new JsonObject { ["name"] = "State", ["values"] = new JsonObject { ["on"] = "On", ["off"] = "Off" } },
                            },
                        },
                    },
                },
            }.ToJsonString());
        }

        return package;
    }

    public static string SensorDocument(string version) => $$"""
        {
          "$schema": "https://schemas.watchpoint.dev/device-type/1.json",
          "id": "{{SensorType}}",
          "version": "{{version}}",
          "role": "device",
          "category": "generic",
          "extends": { "id": "generic.analog-input", "version": "^1.0" },
          "capabilities": [ { "id": "health", "version": "^1.0" }, { "id": "measurement", "version": "^1.0" } ],
          "licenceClass": "light",
          "display": { "icon": "gauge", "symbol": "generic.analog-input", "primaryProperty": "measurement.value" }
        }
        """;

    private const string PulseCapabilityDocument = """
        {
          "$schema": "https://schemas.watchpoint.dev/capability/1.json",
          "id": "vendor.meterPulse",
          "version": "1.0.0",
          "properties": [
            {
              "id": "state",
              "valueType": "enum",
              "enumValues": [ { "code": "on", "severity": "normal" }, { "code": "off", "severity": "normalActive" } ],
              "history": { "mode": "everyChange" },
              "staleAfter": "PT2S"
            }
          ],
          "commands": [],
          "events": []
        }
        """;

    private const string PulseDocument = """
        {
          "$schema": "https://schemas.watchpoint.dev/device-type/1.json",
          "id": "vendor.meter.pulse",
          "version": "1.0.0",
          "role": "device",
          "category": "generic",
          "extends": null,
          "capabilities": [ { "id": "health", "version": "^1.0" }, { "id": "vendor.meterPulse", "version": "^1.0" } ],
          "licenceClass": "light",
          "display": { "icon": "gauge", "symbol": "generic.binary-input", "primaryProperty": "vendor.meterPulse.state" }
        }
        """;

    /// <summary>Installs the package as an upload signed with the node's development key; returns IRT's view of it.</summary>
    public static async Task<Kernel.Results.Result<PackageInfo>> TryInstallAsync(ContractNode node, TestPackage package)
    {
        using var wpkg = new MemoryStream(package.ToWpkg(node.Key));
        return await node.Get<IPackageCatalog>().InstallAsync(wpkg, $"{package.Id}-{package.Version}.wpkg", UserId.New(), TestContext.Current.CancellationToken);
    }

    public static async Task<PackageInfo> InstallAsync(ContractNode node, TestPackage package)
    {
        var installed = await TryInstallAsync(node, package);
        installed.IsSuccess.ShouldBeTrue(installed.IsSuccess ? null : installed.Error.Code.Value + " " + installed.Error.DeveloperDetail);
        return installed.Value;
    }

    public static PackageId PackageId => PackageId.FromTrusted(Id);

    public static SemVersion Version(string version) => SemVersion.Parse(version).Value;
}
