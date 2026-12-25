using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Shouldly;
using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Events;

/// <summary>EVT ↔ every module that raises system events (integration matrix §3).</summary>
[Trait("layer", "C")]
[Trait("spec", "EVT")]
public sealed partial class SystemEventContractTests(PostgresContainerFixture postgres)
{
    private static readonly string[] _cultures = ["en", "fr", "ar"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task X_EVT_ALL_C_001_Every_system_event_a_module_raises_is_registered_translated_and_published()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_EVT_ALL_C_001_Every_system_event_a_module_raises_is_registered_translated_and_published), Ct);
        var catalogue = node.Get<ISystemEventCatalogue>();
        var definitions = catalogue.All;

        // Every kind the code raises is in the catalogue the host composes.
        var raised = RaisedKinds(Path.Combine(ContractNode.RepositoryRoot(), "src", "service"));
        string[] known = ["health.error", "history.lagWarning", "identity.accountLocked", "integrations.hostCrashLoop", "maintenance.started", "rights.changed"];
        known.Except(raised).ShouldBeEmpty("the scan sees every way a module raises an event");
        raised.Except(definitions.Select(d => d.Kind)).ShouldBeEmpty("raised by a module but not registered");

        // The title the journal gives an event exists in every language.
        foreach (var culture in _cultures)
        {
            var texts = JsonNode.Parse(await File.ReadAllTextAsync(
                Path.Combine(ContractNode.RepositoryRoot(), "src", "ui", "packages", "i18n", "locales", culture, "app.json"), Ct))!;
            definitions.Where(d => d.TitleKey != $"events.{d.Kind}.title" || Text(texts, d.TitleKey) is null).Select(d => d.TitleKey)
                .ShouldBeEmpty($"titles missing in {culture}");
        }

        // Each one passes the real publisher and reaches the system stream with its severity.
        var publisher = node.Get<ISystemEventPublisher>();
        var marker = Guid.CreateVersion7();
        foreach (var definition in definitions)
        {
            await publisher.PublishAsync(definition.Kind, Sample(definition), definition.DeviceBound ? marker : null, new RecordOrigin(RecordOriginType.System, marker), Ct);
        }

        var stored = new List<string>();
        await foreach (var record in node.Get<IEventLogReader>().ReadGlobalAsync(LogStream.Sys, 1, Ct))
        {
            if (record.Envelope.Origin.Id == marker)
            {
                var body = JsonNode.Parse(record.Envelope.Body.GetRawText())!;
                stored.Add(body["kind"]!.GetValue<string>());
            }
        }

        stored.Order(StringComparer.Ordinal).ShouldBe(definitions.Where(d => !d.DeviceBound).Select(d => d.Kind));
    }

    [Fact]
    public async Task X_HLT_EVT_C_001_The_health_loops_run_from_the_start_of_the_node_without_failing()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_HLT_EVT_C_001_The_health_loops_run_from_the_start_of_the_node_without_failing), Ct);
        using var admin = await node.AdminAsync(Ct);

        JsonNode? snapshot = null;
        var deadline = DateTime.UtcNow + TestTimeouts.Container;
        while (snapshot is null)
        {
            var body = JsonNode.Parse(await admin.GetStringAsync("api/v1/health", Ct))!;
            snapshot = body["items"]!.AsArray().Count > 0 ? body : null;
            (snapshot is not null || DateTime.UtcNow < deadline).ShouldBeTrue("no health snapshot");
            await Task.Delay(TestTimeouts.PollInterval, TimeProvider.System, Ct);
        }

        snapshot["nodes"]!.AsArray().ShouldHaveSingleItem();
        node.Logs.Entries.Where(e => e.EventId is >= 3703 and <= 3707).Select(e => $"{e.EventId} {e.RenderedMessage} {e.Exception?.Message}")
            .ShouldBeEmpty("no snapshot, event, sink or loop failure");
    }

    /// <summary>The kinds the modules raise: literals given to a publisher, and kind constants of the files that raise events.</summary>
    private static HashSet<string> RaisedKinds(string source)
    {
        var kinds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            var code = File.ReadAllText(file);
            kinds.UnionWith(RaisedLiteral().Matches(code).Select(m => m.Groups["kind"].Value));
            if (RaisesEvents().IsMatch(code))
            {
                kinds.UnionWith(KindConstant().Matches(code).Select(m => m.Groups["kind"].Value));
            }
        }

        return kinds;
    }

    private static Dictionary<string, WpValue> Sample(SystemEventDefinition definition) =>
        definition.Payload.RawElement.GetProperty("properties").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetProperty("type").GetString() switch
        {
            "integer" => WpValue.Int(1),
            "number" => WpValue.Decimal(1.5m),
            "string" => WpValue.String("x"),
            "boolean" => WpValue.Bool(true),
            var other => throw new NotSupportedException($"{definition.Kind}.{p.Name}: {other}"),
        }, StringComparer.Ordinal);

    private static string? Text(JsonNode bundle, string key)
    {
        JsonNode? current = bundle;
        foreach (var part in key.Split('.'))
        {
            current = current is JsonObject o ? o[part] : null;
        }

        return current is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
    }

    [GeneratedRegex("""(?:PublishAsync|new IdentitySystemEvent)\(\s*"(?<kind>[a-z]+\.[A-Za-z]+)["]""")]
    private static partial Regex RaisedLiteral();

    [GeneratedRegex("""ISystemEventPublisher|ISystemEventSink|new SysEventBody|SystemEventDefinition\.Create""")]
    private static partial Regex RaisesEvents();

    [GeneratedRegex("""const string \w+ = "(?<kind>[a-z]+\.[A-Za-z]+)";""")]
    private static partial Regex KindConstant();
}
