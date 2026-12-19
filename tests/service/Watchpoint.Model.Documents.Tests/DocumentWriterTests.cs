using System.Text;
using System.Text.Json.Nodes;
using Shouldly;
using Xunit;

namespace Watchpoint.Model.Documents.Tests;

public sealed class DocumentWriterTests
{
    private static readonly string _repositoryRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../.."));
    private readonly DocumentReader _reader = new(Path.Combine(_repositoryRoot, "schemas"));

    // Every member the capability schema knows, in the canonical form DocumentWriter writes (defaults left out).
    private const string FullCapability = """
    {
      "$schema": "https://schemas.watchpoint.dev/capability/1.json",
      "id": "vendor.everything",
      "version": "1.2.3",
      "properties": [
        {
          "id": "mode",
          "valueType": "enum",
          "enumValues": [ { "code": "idle", "severity": "normal" }, { "code": "busy", "severity": "warning" } ],
          "writable": true,
          "history": { "mode": "everyChange" },
          "staleAfter": "PT10M",
          "default": "idle"
        },
        {
          "id": "level",
          "valueType": "decimal",
          "unit": "Cel",
          "range": { "min": -20, "max": 60.5 },
          "decimals": 1,
          "history": { "mode": "deadband", "type": "percent", "threshold": 0.5, "interval": "PT1H" }
        },
        { "id": "label", "valueType": "string", "maxLength": 40, "default": "none" },
        { "id": "codes", "valueType": "list", "itemType": "integer" },
        {
          "id": "detail",
          "valueType": "object",
          "objectSchema": { "type": "object", "properties": { "name": { "type": "string" } } }
        },
        { "id": "active", "valueType": "boolean", "booleanSeverity": { "true": "alarm", "false": "normal" } }
      ],
      "commands": [
        {
          "id": "set",
          "parameters": { "type": "object", "properties": { "to": { "type": "string", "enum": ["idle", "busy"] } }, "required": ["to"] },
          "risk": "sensitive",
          "timeout": "PT30S",
          "idempotent": true,
          "batchable": true,
          "riskByArgument": { "to": { "busy": "critical" } },
          "expectedEffect": { "property": "vendor.everything.mode", "equals": "busy", "in": ["idle", "busy"], "within": "PT5S" }
        },
        { "id": "reset", "parameters": { "type": "object", "properties": {} } }
      ],
      "events": [
        {
          "id": "tripped",
          "severity": "alarm",
          "payload": { "type": "object", "properties": { "by": { "type": "string" } } },
          "personalData": ["by"]
        },
        { "id": "noted" }
      ]
    }
    """;

    // Every member the device type schema knows, in the canonical form DocumentWriter writes.
    private const string FullDeviceType = """
    {
      "$schema": "https://schemas.watchpoint.dev/device-type/1.json",
      "id": "vendor.everything",
      "version": "2.0.0",
      "role": "device",
      "category": "accessControl",
      "extends": { "id": "ac.door", "version": "^1.0.0" },
      "capabilities": [
        { "id": "health", "version": "^1.0.0" },
        {
          "id": "doorPosition",
          "version": "1.x",
          "optional": true,
          "exclude": { "commands": ["open"], "events": ["forced"], "enumValues": { "position": ["heldOpen"] } }
        }
      ],
      "attributes": { "type": "object", "properties": { "floor": { "type": "integer", "minimum": 0 } } },
      "allowedChildTypes": ["ac.reader", "generic.*"],
      "licenceClass": "light",
      "display": { "icon": "door", "symbol": "door", "primaryProperty": "doorPosition.position" },
      "stateSummary": { "overrides": [ { "property": "doorPosition.position", "values": ["forced", 3, true], "state": "alarm" } ] },
      "defaultAlarmRules": ["doorForced"],
      "defaultLinks": [ { "kind": "cameraViews", "peerCategory": "video" }, { "kind": "partOf", "peerType": "ac.door" } ]
    }
    """;

    [Fact]
    public void MOD_U_039_Every_standard_capability_reads_back_from_its_written_form()
    {
        var files = Directory.GetFiles(Path.Combine(_repositoryRoot, "types", "capabilities"), "*.json");
        files.ShouldNotBeEmpty();
        foreach (var file in files)
        {
            var read = _reader.ReadCapability(File.ReadAllBytes(file), file);
            read.IsSuccess.ShouldBeTrue(file);
            var written = DocumentWriter.WriteCapability(read.Value);

            var again = _reader.ReadCapability(written, file);
            again.IsSuccess.ShouldBeTrue($"{Path.GetFileName(file)}: {Describe(again)} in {Encoding.UTF8.GetString(written)}");
            Encoding.UTF8.GetString(DocumentWriter.WriteCapability(again.Value)).ShouldBe(Encoding.UTF8.GetString(written), file);
        }
    }

    [Fact]
    public void MOD_U_039_Every_standard_device_type_reads_back_from_its_written_form()
    {
        var files = Directory.GetFiles(Path.Combine(_repositoryRoot, "types", "device-types"), "*.json");
        files.ShouldNotBeEmpty();
        foreach (var file in files)
        {
            var read = _reader.ReadDeviceType(File.ReadAllBytes(file), file);
            read.IsSuccess.ShouldBeTrue(file);
            var written = DocumentWriter.WriteDeviceType(read.Value);

            var again = _reader.ReadDeviceType(written, file);
            again.IsSuccess.ShouldBeTrue($"{Path.GetFileName(file)}: {Describe(again)} in {Encoding.UTF8.GetString(written)}");
            Encoding.UTF8.GetString(DocumentWriter.WriteDeviceType(again.Value)).ShouldBe(Encoding.UTF8.GetString(written), file);
        }
    }

    [Fact]
    public void MOD_U_039_Capability_with_every_member_is_written_as_read()
    {
        var read = _reader.ReadCapability(Encoding.UTF8.GetBytes(FullCapability), "full.json");
        read.IsSuccess.ShouldBeTrue(Describe(read));

        var written = Encoding.UTF8.GetString(DocumentWriter.WriteCapability(read.Value));

        JsonNode.DeepEquals(JsonNode.Parse(written), JsonNode.Parse(FullCapability)).ShouldBeTrue(written);
    }

    [Fact]
    public void MOD_U_039_Device_type_with_every_member_is_written_as_read()
    {
        var read = _reader.ReadDeviceType(Encoding.UTF8.GetBytes(FullDeviceType), "full.json");
        read.IsSuccess.ShouldBeTrue(Describe(read));

        var written = Encoding.UTF8.GetString(DocumentWriter.WriteDeviceType(read.Value));

        JsonNode.DeepEquals(JsonNode.Parse(written), JsonNode.Parse(FullDeviceType)).ShouldBeTrue(written);
    }

    [Fact]
    public void MOD_U_039_Durations_are_written_in_ISO_8601()
    {
        var read = _reader.ReadCapability(Encoding.UTF8.GetBytes(FullCapability), "full.json").Value;
        var command = read.Commands[0] with { Timeout = TimeSpan.FromMilliseconds(1500) };

        var written = Encoding.UTF8.GetString(DocumentWriter.WriteCapability(read with { Commands = [command] }));

        written.ShouldContain("\"timeout\":\"PT1.5S\"");
        written.ShouldNotContain("00:00");
    }

    private static string Describe<T>(Watchpoint.Kernel.Results.Result<T> result) =>
        result.IsSuccess ? "ok" : string.Join("; ", result.Error.FieldErrors.Select(e => $"{e.Path} {e.Code.Value}"));
}
