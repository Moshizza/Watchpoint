using System.Text;
using System.Text.Json;
using Shouldly;
using Watchpoint.Kernel.Results;
using Xunit;

namespace Watchpoint.Model.Documents.Tests;

public sealed class DocumentReaderTests
{
    private static readonly string _schemasDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../schemas"));
    private readonly DocumentReader _reader = new(_schemasDir);

    [Fact]
    public void SCM_U_001_Valid_capability_parses()
    {
        string json = """
        {
          "$schema": "https://schemas.watchpoint.dev/capability/1.json",
          "id": "doorPosition",
          "version": "1.0.0",
          "properties": [
            {
              "id": "position",
              "valueType": "enum",
              "enumValues": [
                { "code": "closed",   "severity": "normal" },
                { "code": "open",     "severity": "normalActive" },
                { "code": "heldOpen", "severity": "warning" },
                { "code": "forced",   "severity": "alarm" },
                { "code": "unknown",  "severity": "unknown" }
              ],
              "writable": false,
              "history": { "mode": "everyChange" },
              "staleAfter": "PT10M"
            }
          ],
          "commands": [],
          "events": [
            { "id": "forced",   "severity": "alarm",   "payload": { "type": "object", "properties": {} } },
            { "id": "heldOpen", "severity": "warning", "payload": { "type": "object", "properties": { "openFor": { "type": "duration" } } } }
          ]
        }
        """;

        var res = _reader.ReadCapability(Encoding.UTF8.GetBytes(json), "cap.json");
        res.IsSuccess.ShouldBeTrue();
        var doc = res.Value;
        doc.Id.Value.ShouldBe("doorPosition");
        doc.Properties.Count.ShouldBe(1);
        doc.Events.Count.ShouldBe(2);
    }

    [Fact]
    public void SCM_U_002_Unknown_top_level_property_rejected()
    {
        string json = """
        {
          "$schema": "https://schemas.watchpoint.dev/capability/1.json",
          "id": "doorPosition",
          "version": "1.0.0",
          "foo": 1,
          "properties": [],
          "commands": [],
          "events": []
        }
        """;

        var res = _reader.ReadCapability(Encoding.UTF8.GetBytes(json), "cap.json");
        res.IsSuccess.ShouldBeFalse();
        res.Error.FieldErrors.ShouldContain(e => e.Path.Contains("foo"));
    }

    [Fact]
    public void SCM_U_003_X_extensions_accepted()
    {
        string json = """
        {
          "$schema": "https://schemas.watchpoint.dev/capability/1.json",
          "id": "doorPosition",
          "version": "1.0.0",
          "x-note": "a",
          "properties": [],
          "commands": [],
          "events": []
        }
        """;

        var res = _reader.ReadCapability(Encoding.UTF8.GetBytes(json), "cap.json");
        res.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void SCM_U_004_Enum_property_without_values_rejected()
    {
        string json = """
        {
          "$schema": "https://schemas.watchpoint.dev/capability/1.json",
          "id": "doorPosition",
          "version": "1.0.0",
          "properties": [
            {
              "id": "position",
              "valueType": "enum"
            }
          ],
          "commands": [],
          "events": []
        }
        """;

        var res = _reader.ReadCapability(Encoding.UTF8.GetBytes(json), "cap.json");
        res.IsSuccess.ShouldBeFalse();
        res.Error.FieldErrors.ShouldContain(e => e.Path.Contains("properties/0") || e.Path.Contains("enumValues"));
    }

    [Fact]
    public void SCM_U_005_Duplicate_enum_codes_rejected()
    {
        string json = """
        {
          "$schema": "https://schemas.watchpoint.dev/capability/1.json",
          "id": "doorPosition",
          "version": "1.0.0",
          "properties": [
            {
              "id": "position",
              "valueType": "enum",
              "enumValues": [
                { "code": "open", "severity": "normal" },
                { "code": "open", "severity": "alarm" }
              ]
            }
          ],
          "commands": [],
          "events": []
        }
        """;

        var res = _reader.ReadCapability(Encoding.UTF8.GetBytes(json), "cap.json");
        res.IsSuccess.ShouldBeFalse();
        res.Error.FieldErrors.ShouldContain(e => e.Code == CommonErrorCodes.ValueDuplicate);
    }

    [Fact]
    public void SCM_U_006_Unit_on_non_number_rejected()
    {
        string json = """
        {
          "$schema": "https://schemas.watchpoint.dev/capability/1.json",
          "id": "doorPosition",
          "version": "1.0.0",
          "properties": [
            {
              "id": "position",
              "valueType": "string",
              "unit": "m"
            }
          ],
          "commands": [],
          "events": []
        }
        """;

        var res = _reader.ReadCapability(Encoding.UTF8.GetBytes(json), "cap.json");
        res.IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public void SCM_U_007_Range_min_greater_than_max_rejected()
    {
        string json = """
        {
          "$schema": "https://schemas.watchpoint.dev/capability/1.json",
          "id": "doorPosition",
          "version": "1.0.0",
          "properties": [
            {
              "id": "level",
              "valueType": "integer",
              "range": { "min": 100, "max": 10 }
            }
          ],
          "commands": [],
          "events": []
        }
        """;

        var res = _reader.ReadCapability(Encoding.UTF8.GetBytes(json), "cap.json");
        res.IsSuccess.ShouldBeFalse();
        res.Error.FieldErrors.ShouldContain(e => e.Code == CommonErrorCodes.ValueOutOfRange);
    }

    [Fact]
    public void SCM_U_008_Deadband_on_non_number_rejected()
    {
        string json = """
        {
          "$schema": "https://schemas.watchpoint.dev/capability/1.json",
          "id": "doorPosition",
          "version": "1.0.0",
          "properties": [
            {
              "id": "position",
              "valueType": "string",
              "history": { "mode": "deadband" }
            }
          ],
          "commands": [],
          "events": []
        }
        """;

        var res = _reader.ReadCapability(Encoding.UTF8.GetBytes(json), "cap.json");
        res.IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public void SCM_U_009_Command_timeout_over_PT10M_rejected()
    {
        string json = """
        {
          "$schema": "https://schemas.watchpoint.dev/capability/1.json",
          "id": "doorPosition",
          "version": "1.0.0",
          "properties": [],
          "commands": [
            {
              "id": "open",
              "timeout": "PT11M"
            }
          ],
          "events": []
        }
        """;

        var res = _reader.ReadCapability(Encoding.UTF8.GetBytes(json), "cap.json");
        res.IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public void SCM_U_010_Invalid_duration_format_rejected()
    {
        string json = """
        {
          "$schema": "https://schemas.watchpoint.dev/capability/1.json",
          "id": "doorPosition",
          "version": "1.0.0",
          "properties": [
            {
              "id": "position",
              "valueType": "string",
              "staleAfter": "10s"
            }
          ],
          "commands": [],
          "events": []
        }
        """;

        var res = _reader.ReadCapability(Encoding.UTF8.GetBytes(json), "cap.json");
        res.IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public void SCM_U_011_Parameter_schema_unsupported_keyword_rejected()
    {
        string json = """
        {
          "type": "object",
          "properties": {
            "mode": { "type": "string" }
          },
          "oneOf": []
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var res = ParameterSchema.Parse(doc.RootElement);
        res.IsSuccess.ShouldBeFalse();
        res.Error.FieldErrors.ShouldContain(e => e.Path.Contains("oneOf"));
    }

    [Fact]
    public void SCM_U_012_Parameter_schema_nested_object_depth_2_rejected()
    {
        string json = """
        {
          "type": "object",
          "properties": {
            "level1": {
              "type": "object",
              "properties": {
                "level2": {
                  "type": "object",
                  "properties": {
                    "level3": { "type": "string" }
                  }
                }
              }
            }
          }
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var res = ParameterSchema.Parse(doc.RootElement);
        res.IsSuccess.ShouldBeFalse();
        res.Error.FieldErrors.ShouldContain(e => e.Code == CommonErrorCodes.ValueOutOfRange);
    }

    [Fact]
    public void SCM_U_013_Parameter_schema_validates_values()
    {
        string schemaJson = """
        {
          "type": "object",
          "properties": {
            "mode":     { "type": "string", "enum": ["full", "partial"], "default": "full" },
            "duration": { "type": "duration", "minimum": "PT1S", "maximum": "PT1H", "default": "PT5S" },
            "level":    { "type": "integer", "minimum": 0, "maximum": 100 },
            "host":     { "type": "string", "format": "hostname", "maxLength": 253 },
            "port":     { "type": "integer", "minimum": 1, "maximum": 65535, "default": 443 },
            "useTls":   { "type": "boolean", "default": true },
            "camera":   { "type": "entityRef", "entity": "device", "deviceCategory": "video" },
            "tags":     { "type": "array", "items": { "type": "string" }, "maxItems": 20 }
          },
          "required": ["mode"]
        }
        """;

        using var sDoc = JsonDocument.Parse(schemaJson);
        var schema = ParameterSchema.Parse(sDoc.RootElement).Value;

        // invalid mode
        using var val1 = JsonDocument.Parse("""{ "mode": "x" }""");
        var errors1 = schema.Validate(val1.RootElement);
        errors1.ShouldContain(e => e.Path == "/mode" && e.Code == CommonErrorCodes.ValueNotAllowed);

        // missing required mode
        using var val2 = JsonDocument.Parse("""{ "port": 80 }""");
        var errors2 = schema.Validate(val2.RootElement);
        errors2.ShouldContain(e => e.Path == "/mode" && e.Code == CommonErrorCodes.ValueRequired);
    }

    [Fact]
    public void SCM_U_014_Parameter_schema_defaults_applied()
    {
        string schemaJson = """
        {
          "type": "object",
          "properties": {
            "mode":     { "type": "string", "enum": ["full", "partial"], "default": "full" },
            "duration": { "type": "duration", "default": "PT5S" },
            "port":     { "type": "integer", "default": 443 },
            "useTls":   { "type": "boolean", "default": true }
          }
        }
        """;

        using var sDoc = JsonDocument.Parse(schemaJson);
        var schema = ParameterSchema.Parse(sDoc.RootElement).Value;

        using var val = JsonDocument.Parse("{}");
        var withDefaults = schema.ApplyDefaults(val.RootElement);

        withDefaults.GetProperty("mode").GetString().ShouldBe("full");
        withDefaults.GetProperty("duration").GetString().ShouldBe("PT5S");
        withDefaults.GetProperty("port").GetInt32().ShouldBe(443);
        withDefaults.GetProperty("useTls").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public void SCM_U_015_VisibleWhen_referencing_unknown_field_rejected()
    {
        string schemaJson = """
        {
          "type": "object",
          "properties": {
            "port": { "type": "integer" }
          },
          "x-wp-ui": {
            "visibleWhen": {
              "port": { "field": "unknownField", "equals": true }
            }
          }
        }
        """;

        using var doc = JsonDocument.Parse(schemaJson);
        var res = ParameterSchema.Parse(doc.RootElement);
        res.IsSuccess.ShouldBeFalse();
        res.Error.FieldErrors.ShouldContain(e => e.Path.Contains("visibleWhen/port/field"));
    }

    [Fact]
    public void SCM_U_016_Device_type_example_parses()
    {
        string json = """
        {
          "$schema": "https://schemas.watchpoint.dev/device-type/1.json",
          "id": "ac.door",
          "version": "1.0.0",
          "role": "device",
          "category": "accessControl",
          "extends": null,
          "capabilities": [
            { "id": "health", "version": "^1.0" },
            { "id": "doorPosition", "version": "^1.0" },
            { "id": "lockable", "version": "^1.0" },
            { "id": "openable", "version": "^1.0" },
            { "id": "doorMode", "version": "^1.0", "exclude": { "commands": [] , "enumValues": { "mode": ["emergencyClose"] } } },
            { "id": "accessEvents", "version": "^1.0" },
            { "id": "tamper", "version": "^1.0", "optional": true }
          ],
          "attributes": {
            "type": "object",
            "properties": {
              "heldOpenAfter": { "type": "duration", "default": "PT60S", "minimum": "PT5S", "maximum": "PT1H" }
            }
          },
          "allowedChildTypes": ["ac.reader", "ac.lock", "generic.binary-input"],
          "licenceClass": "full",
          "display": {
            "icon": "door",
            "symbol": "ac.door",
            "primaryProperty": "doorPosition.position"
          },
          "stateSummary": {
            "overrides": [
              { "property": "lockable.lockState", "values": ["unlocked"], "state": "normalActive" }
            ]
          },
          "defaultAlarmRules": ["std.ac.door.forced", "std.ac.door.heldOpen", "std.health.offline"],
          "defaultLinks": [{ "kind": "cameraViews", "peerCategory": "video" }]
        }
        """;

        var res = _reader.ReadDeviceType(Encoding.UTF8.GetBytes(json), "type.json");
        res.IsSuccess.ShouldBeTrue();
        var doc = res.Value;
        doc.Id.Value.ShouldBe("ac.door");
        doc.Role.ShouldBe(TypeRole.Device);
        doc.Category.ShouldBe(Category.AccessControl);
        doc.Capabilities.Count.ShouldBe(7);
    }

    [Fact]
    public void SCM_U_017_Device_type_role_category_invalid_rejected()
    {
        string json = """
        {
          "$schema": "https://schemas.watchpoint.dev/device-type/1.json",
          "id": "ac.door",
          "version": "1.0.0",
          "role": "invalidRole",
          "category": "invalidCategory",
          "extends": null,
          "capabilities": [
            { "id": "health", "version": "^1.0" }
          ],
          "licenceClass": "full",
          "display": {
            "icon": "door",
            "symbol": "ac.door",
            "primaryProperty": "health.connectivity"
          }
        }
        """;

        var res = _reader.ReadDeviceType(Encoding.UTF8.GetBytes(json), "type.json");
        res.IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public void SCM_U_018_Manifest_example_parses()
    {
        string json = """
        {
          "$schema": "https://schemas.watchpoint.dev/manifest/1.json",
          "id": "watchpoint.integration.simulator",
          "version": "1.0.0",
          "vendor": "Watchpoint",
          "category": "generic",
          "contract": "^1.0",
          "minWatchpointVersion": "1.0.0",
          "platforms": ["win-x64", "linux-x64", "linux-arm64"],
          "nativeCode": false,
          "isolation": "inProcessAllowed",
          "licence": { "featureKey": "int.simulator", "class": "included" },
          "connectors": [
            {
              "class": "Watchpoint.Integration.Simulator::Watchpoint.Integration.Simulator.SimulatorConnector",
              "serverType": "sim.server",
              "supportedVendorVersions": "*",
              "features": ["discovery", "liveObservation", "stateRefresh", "commandExecution", "eventCatchUp", "diagnostics"],
              "settingsSchema": "settings/simulator.settings.json",
              "secretsSchema": { "fields": [] },
              "limits": { "devicesPerConnection": 50000, "commandsPerSecond": 500 }
            }
          ],
          "types": ["types/sim.server.json"],
          "capabilities": [],
          "ruleTemplates": [],
          "symbols": "symbols/",
          "i18n": "i18n/",
          "docs": "docs/",
          "privacy": { "personalData": [] },
          "files": [
            { "path": "lib/Watchpoint.Integration.Simulator.dll", "sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" }
          ]
        }
        """;

        var res = _reader.ReadManifest(Encoding.UTF8.GetBytes(json), "manifest.json");
        res.IsSuccess.ShouldBeTrue();
        var doc = res.Value;
        doc.Id.Value.ShouldBe("watchpoint.integration.simulator");
        doc.Connectors.Count.ShouldBe(1);
    }

    [Fact]
    public void SCM_U_019_Manifest_native_code_without_isolatedRequired_rejected()
    {
        string json = """
        {
          "$schema": "https://schemas.watchpoint.dev/manifest/1.json",
          "id": "watchpoint.integration.simulator",
          "version": "1.0.0",
          "vendor": "Watchpoint",
          "category": "generic",
          "contract": "^1.0",
          "minWatchpointVersion": "1.0.0",
          "platforms": ["win-x64"],
          "nativeCode": true,
          "isolation": "inProcessAllowed",
          "licence": { "class": "included" },
          "connectors": [
            {
              "class": "Assembly::Type",
              "serverType": "sim.server",
              "supportedVendorVersions": "*",
              "features": ["discovery"],
              "settingsSchema": "settings.json",
              "secretsSchema": { "fields": [] }
            }
          ],
          "types": [],
          "capabilities": [],
          "ruleTemplates": [],
          "files": []
        }
        """;

        var res = _reader.ReadManifest(Encoding.UTF8.GetBytes(json), "manifest.json");
        res.IsSuccess.ShouldBeFalse();
        res.Error.FieldErrors.ShouldContain(e => e.Code.Value == "scm.manifest.native_requires_isolation");
    }

    [Fact]
    public void SCM_U_020_Manifest_class_format_invalid_rejected()
    {
        string json = """
        {
          "$schema": "https://schemas.watchpoint.dev/manifest/1.json",
          "id": "watchpoint.integration.simulator",
          "version": "1.0.0",
          "vendor": "Watchpoint",
          "category": "generic",
          "contract": "^1.0",
          "minWatchpointVersion": "1.0.0",
          "platforms": ["win-x64"],
          "nativeCode": false,
          "isolation": "inProcessAllowed",
          "licence": { "class": "included" },
          "connectors": [
            {
              "class": "Foo.Bar",
              "serverType": "sim.server",
              "supportedVendorVersions": "*",
              "features": ["discovery"],
              "settingsSchema": "settings.json",
              "secretsSchema": { "fields": [] }
            }
          ],
          "types": [],
          "capabilities": [],
          "ruleTemplates": [],
          "files": []
        }
        """;

        var res = _reader.ReadManifest(Encoding.UTF8.GetBytes(json), "manifest.json");
        res.IsSuccess.ShouldBeFalse();
        res.Error.FieldErrors.ShouldContain(e => e.Path.Contains("class"));
    }

    [Fact]
    public void MOD_U_036_ParameterSchema_checks_minimum_and_maximum_of_numbers()
    {
        var schema = ParameterSchema.Parse(JsonDocument.Parse("""
            {"type":"object","properties":{
              "port":{"type":"integer","minimum":1,"maximum":65535},
              "ratio":{"type":"number","minimum":0},
              "level":{"type":"integer","maximum":10},
              "window":{"type":"duration","minimum":"PT1S","maximum":"PT1H"},
              "name":{"type":"string"}}}
            """).RootElement).Value;
        JsonElement Doc(string json) => JsonDocument.Parse(json).RootElement.Clone();

        // The bounds themselves are allowed (inclusive).
        schema.Validate(Doc("""{"port":1,"ratio":0,"level":10}""")).ShouldBeEmpty();
        schema.Validate(Doc("""{"port":65535,"ratio":1000000.5,"level":-5}""")).ShouldBeEmpty();

        // Outside: out_of_range at the field, with both bounds as arguments (null where the side is open).
        var errors = schema.Validate(Doc("""{"port":0,"ratio":-0.1,"level":11}"""));
        errors.Count.ShouldBe(3);
        var port = errors.Single(e => e.Path == "/port");
        port.Code.Value.ShouldBe("common.value.out_of_range");
        (port.Args["min"], port.Args["max"]).ShouldBe((1.0, 65535.0));
        var ratio = errors.Single(e => e.Path == "/ratio");
        (ratio.Args["min"], ratio.Args["max"]).ShouldBe((0.0, null));
        var level = errors.Single(e => e.Path == "/level");
        (level.Args["min"], level.Args["max"]).ShouldBe((null, 10.0));
        schema.Validate(Doc("""{"port":65536}""")).Single().Path.ShouldBe("/port");

        // A value of the wrong type is a format error only, not also a range error; durations and strings carry no numeric bounds here.
        var wrongType = schema.Validate(Doc("""{"port":"80","ratio":1.5,"window":"PT2H","name":"x"}"""));
        wrongType.Select(e => (e.Path, e.Code.Value)).ShouldBe([("/port", "common.value.invalid_format")]);
        schema.Validate(Doc("""{"port":80.5}""")).Single().Code.Value.ShouldBe("common.value.invalid_format");
    }

    [Fact]
    public void MOD_U_037_Manifest_declares_permissions_and_connector_limits()
    {
        static string Manifest(string permissions, string limits) => """
            {"$schema":"https://schemas.watchpoint.dev/manifest/1.json","id":"acme.integration.demo","version":"1.0.0","vendor":"Acme","category":"generic","contract":"^1.0",
             "minWatchpointVersion":"1.0.0","platforms":["linux-x64"],"nativeCode":false,"isolation":"inProcessAllowed","licence":{"class":"included"},__PERMISSIONS__
             "connectors":[{"class":"A::A.C","serverType":"demo.server","supportedVendorVersions":"*","features":["discovery"],"settingsSchema":{"type":"object","properties":{}},
               "secretsSchema":{"fields":[]}__LIMITS__}],
             "types":[],"capabilities":[],"ruleTemplates":[],"files":[{"path":"lib/A.dll","sha256":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}]}
            """.Replace("__PERMISSIONS__", permissions, StringComparison.Ordinal).Replace("__LIMITS__", limits, StringComparison.Ordinal);
        Result<ManifestDocument> Read(string permissions, string limits) => _reader.ReadManifest(Encoding.UTF8.GetBytes(Manifest(permissions, limits)), "manifest.json");

        // Declared values are read; nothing declared means no permissions and no limits.
        var full = Read("\"permissions\":[\"inboundTcp\",\"inboundUdp\"],", ""","limits":{"devicesPerConnection":100,"maxConcurrency":8,"silenceTimeout":"PT2H"}""").Value;
        full.Permissions.ShouldBe(["inboundTcp", "inboundUdp"]);
        var limits = full.Connectors.Single().Limits!;
        (limits.DevicesPerConnection, limits.MaxConcurrency, limits.SilenceTimeout, limits.CommandsPerSecond).ShouldBe((100, 8, TimeSpan.FromHours(2), null));
        var none = Read(string.Empty, string.Empty).Value;
        none.Permissions.ShouldNotBeNull().ShouldBeEmpty();
        none.Connectors.Single().Limits.ShouldBeNull();
        Read("\"permissions\":[],", string.Empty).Value.Permissions.ShouldBeEmpty();

        // Unknown or repeated permissions, a gate size outside 1–256 and a silence timeout that is not a positive duration are refused with their path.
        string[] Paths(Result<ManifestDocument> r) => [.. r.Error.FieldErrors.Select(e => e.Path)];
        Read("\"permissions\":[\"root\"],", string.Empty).IsSuccess.ShouldBeFalse();
        Read("\"permissions\":[\"inboundTcp\",\"inboundTcp\"],", string.Empty).IsSuccess.ShouldBeFalse();
        Read(string.Empty, ""","limits":{"maxConcurrency":0}""").IsSuccess.ShouldBeFalse();
        Read(string.Empty, ""","limits":{"maxConcurrency":257}""").IsSuccess.ShouldBeFalse();
        Read(string.Empty, ""","limits":{"silenceTimeout":"2 hours"}""").IsSuccess.ShouldBeFalse();
        Paths(Read(string.Empty, ""","limits":{"silenceTimeout":"PT0S"}""")).ShouldContain("/connectors/0/limits/silenceTimeout");
        Read(string.Empty, ""","limits":{"timeout":5}""").IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public void SCM_U_045_Manifest_declares_settings_migrations()
    {
        Result<ManifestDocument> Read(string? migrations) => _reader.ReadManifest(Encoding.UTF8.GetBytes("""
            {"$schema":"https://schemas.watchpoint.dev/manifest/1.json","id":"acme.integration.demo","version":"2.0.0","vendor":"Acme","category":"generic","contract":"^1.0",
             "minWatchpointVersion":"1.0.0","platforms":["linux-x64"],"nativeCode":false,"isolation":"inProcessAllowed","licence":{"class":"included"},
             "connectors":[{"class":"A::A.C","serverType":"demo.server","supportedVendorVersions":"*","features":[],"settingsSchema":{"type":"object","properties":{}},
               "secretsSchema":{"fields":[]}__MIGRATIONS__}],
             "types":[],"capabilities":[],"ruleTemplates":[],"files":[{"path":"lib/A.dll","sha256":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}]}
            """.Replace("__MIGRATIONS__", migrations is null ? string.Empty : ",\"settingsMigrations\":" + migrations, StringComparison.Ordinal)), "manifest.json");
        string[] Paths(string migrations) => [.. Read(migrations).Error.FieldErrors.Select(e => e.Path)];

        Read(null).Value.Connectors.Single().SettingsMigrations.ShouldBeEmpty();
        var read = Read("""
            [{"from":"^1.0","to":"1.2.0","patch":[{"op":"move","from":"/url","path":"/endpoint/url"}]},
             {"from":"^1.0","to":"2.0.0","patch":[{"op":"add","path":"/tls","value":null}]}]
            """).Value.Connectors.Single().SettingsMigrations;
        read.Select(m => m.To.ToString()).ShouldBe(["1.2.0", "2.0.0"]);
        read[0].Patch.Single().ShouldBe(new SettingsPatchDoc("move", "/endpoint/url", "/url"));
        read[1].Patch.Single().Value!.Value.ValueKind.ShouldBe(JsonValueKind.Null);

        // Refused by the schema: an unknown operation, the whole document as target, a pointer without slash, no operation, no target version.
        foreach (var patch in new[] { """[{"op":"merge","path":"/a"}]""", """[{"op":"remove","path":""}]""", """[{"op":"remove","path":"a"}]""", "[]" })
        {
            Read($$"""[{"from":"^1.0","to":"2.0.0","patch":{{patch}}}]""").IsSuccess.ShouldBeFalse(patch);
        }

        Read("""[{"from":"^1.0","patch":[{"op":"remove","path":"/a"}]}]""").IsSuccess.ShouldBeFalse();

        const string Root = "/connectors/0/settingsMigrations";
        Paths("""[{"from":"1.x.y","to":"2.0","patch":[{"op":"remove","path":"/a"}]}]""").ShouldBe([Root + "/0/from", Root + "/0/to"], ignoreOrder: true);
        Paths("""[{"from":"^1.0","to":"2.1.0","patch":[{"op":"remove","path":"/a"}]}]""").ShouldBe([Root + "/0/to"]);
        Paths("""[{"from":"^1.0","to":"2.0.0","patch":[{"op":"remove","path":"/a"}]},{"from":"^1.0","to":"1.5.0","patch":[{"op":"remove","path":"/a"}]}]""")
            .ShouldBe([Root + "/1/to"]);
        Paths("""[{"from":"^1.0","to":"2.0.0","patch":[{"op":"replace","path":"/a"},{"op":"copy","path":"/a"},{"op":"move","from":"/a","path":"/a/b"}]}]""")
            .ShouldBe([Root + "/0/patch/0/value", Root + "/0/patch/1/from", Root + "/0/patch/2/path"]);
    }

    [Fact]
    public void SCM_U_041_Manifest_declares_diagnostic_actions()
    {
        static string Manifest(string features, string actions) => """
            {"$schema":"https://schemas.watchpoint.dev/manifest/1.json","id":"acme.integration.demo","version":"1.0.0","vendor":"Acme","category":"generic","contract":"^1.0",
             "minWatchpointVersion":"1.0.0","platforms":["linux-x64"],"nativeCode":false,"isolation":"inProcessAllowed","licence":{"class":"included"},
             "connectors":[{"class":"A::A.C","serverType":"demo.server","supportedVendorVersions":"*","features":[__FEATURES__],"settingsSchema":{"type":"object","properties":{}},
               "secretsSchema":{"fields":[]}__ACTIONS__}],
             "types":[],"capabilities":[],"ruleTemplates":[],"files":[{"path":"lib/A.dll","sha256":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}]}
            """.Replace("__FEATURES__", features, StringComparison.Ordinal).Replace("__ACTIONS__", actions, StringComparison.Ordinal);
        Result<ManifestDocument> Read(string actions, string features = "\"diagnostics\"") =>
            _reader.ReadManifest(Encoding.UTF8.GetBytes(Manifest(features, actions.Length == 0 ? actions : ",\"diagnosticActions\":" + actions)), "manifest.json");
        string[] Paths(Result<ManifestDocument> r) => [.. r.Error.FieldErrors.Select(e => e.Path)];

        // Optional: a manifest without the field stays valid and declares none.
        Read(string.Empty).Value.Connectors.Single().DiagnosticActions.ShouldBeEmpty();
        Read("[]", "\"discovery\"").Value.Connectors.Single().DiagnosticActions.ShouldBeEmpty();

        var actions = Read("""[{"id":"stats"},{"id":"walk","writesToDevice":true,"parameters":{"type":"object","properties":{"root":{"type":"string"}},"required":["root"]}}]""").Value.Connectors.Single().DiagnosticActions;
        actions.Select(a => a.Id).ShouldBe(["stats", "walk"]);
        actions[0].Parameters.ShouldBeNull();
        actions.Select(a => a.WritesToDevice).ShouldBe([false, true]);
        Read("""[{"id":"walk","writesToDevice":"yes"}]""").IsSuccess.ShouldBeFalse();
        actions[1].Parameters!.Validate(JsonSerializer.SerializeToElement(new { })).Single().Path.ShouldBe("/root");

        // Refused: no id, a malformed id, an unknown member, the same id twice, actions without the diagnostics feature, a parameter schema outside SCM §4.4.
        Read("""[{}]""").IsSuccess.ShouldBeFalse();
        Read("""[{"id":"Walk all"}]""").IsSuccess.ShouldBeFalse();
        Read("""[{"id":"walk","title":"Walk"}]""").IsSuccess.ShouldBeFalse();
        Read("""[{"id":"walk","parameters":{"type":"object","properties":{"root":{"type":"string","oneOf":[]}}}}]""").IsSuccess.ShouldBeFalse();
        var twice = Read("""[{"id":"walk"},{"id":"walk"}]""");
        Paths(twice).ShouldBe(["/connectors/0/diagnosticActions/1/id"]);
        twice.Error.FieldErrors.Single().Code.Value.ShouldBe("common.value.duplicate");
        var without = Read("""[{"id":"walk"}]""", "\"discovery\"");
        Paths(without).ShouldBe(["/connectors/0/diagnosticActions"]);
        without.Error.FieldErrors.Single().Code.Value.ShouldBe("scm.manifest.actions_require_diagnostics");
        Paths(Read("""[{"id":"walk","parameters":{"type":"object","properties":{},"x-wp-ui":{"visibleWhen":{"a":{"field":"missing"}}}}}]"""))
            .ShouldBe(["/connectors/0/diagnosticActions/0/parameters/x-wp-ui/visibleWhen/a/field"]);
    }
}
