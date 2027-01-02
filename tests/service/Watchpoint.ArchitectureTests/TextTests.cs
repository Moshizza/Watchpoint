using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;
using Found = Watchpoint.ArchitectureTests.SourceValues.Found;

namespace Watchpoint.ArchitectureTests;

/// <summary>Everything that has a name in the interface has a text in English, French and Arabic, whatever module it comes from (spec UIC §8).</summary>
public sealed partial class TextTests(SourceValuesFixture source) : IClassFixture<SourceValuesFixture>
{
    private static readonly Dictionary<(string Language, string Bundle), JsonNode> _bundles = new[] { "en", "fr", "ar" }
        .SelectMany(language => new[] { "app", "errors" }.Select(bundle => (language, bundle)))
        .ToDictionary(b => b, b => JsonNode.Parse(File.ReadAllText(Path.Combine(RepositoryPaths.Root, "src", "ui", "packages", "i18n", "locales", b.language, b.bundle + ".json")))!);

    /// <summary>
    /// Places that read an error code which was written elsewhere, and how the written one is looked at. The search ends there: such a place adds no code of its own. A
    /// place that the search cannot follow and that is not here fails the test, and so does one that is here and gone.
    /// </summary>
    private static readonly Dictionary<string, string> _read = new(StringComparer.Ordinal)
    {
        ["AlarmObjectTypes.cs p.Code"] = "a problem of a rule: the constants of AlarmErrors",
        ["ErrorProto.cs error.Code"] = "an error of the other side of a link: its own Error",
        ["ErrorProto.cs f.Code"] = "an error of the other side of a link: its own Error",
        ["ErrorProto.cs parsed"] = "the same code, read",
        ["LiveRefusals.cs refusal.Message"] = "only looked at, to log it",
        ["PtzMessages.cs answer.Error"] = "an error of another node: its own Error",
        ["RemoteConnector.cs ex.Message.Split(':', 2)[0]"] = "the code an exception starts with: the constants of IntegrationErrors",
        ["ScriptResults.cs error.Code"] = "an error of the script host: the constants of ScriptErrors",
        ["StoreMessages.cs answer.Error"] = "an error of another node: its own Error",
    };

    [Fact]
    public void UIC_U_130_Every_error_and_problem_code_has_a_text()
    {
        List<Found> found =
        [
            .. source.Values.Of("Watchpoint.Kernel.Ids.ErrorCode", "value", _read.Keys),
            .. source.Values.Of("Watchpoint.Configuration.Contracts.Problem", "Code", _read.Keys),
        ];
        found.Where(f => f.Text is null).Select(f => f.Place).Distinct().Order(StringComparer.Ordinal).ShouldBe(_read.Keys.Order(StringComparer.Ordinal));

        var codes = found.Select(f => f.Text).OfType<string>().Concat(source.Values.Constants("Errors", "ErrorCodes", "ProblemCodes")).Where(c => Code().IsMatch(c));
        Missing("errors", codes, "config.reference.missing", "scm.manifest.file_missing").ShouldBeEmpty();
    }

    [Fact]
    public void UIC_U_131_Every_audited_action_has_a_text_and_its_family_a_name()
    {
        var found = source.Values.Of("Watchpoint.Audit.Contracts.AuditAction", "Value");

        // The reader of the trail takes what was written.
        found.Where(f => f.Text is null).Select(f => f.Place).Distinct().ShouldBe(["AuditQueryService.cs row.Action"]);

        var actions = found.Select(f => f.Text).OfType<string>().Distinct().ToList();
        Missing("app", actions.Select(a => "audit.action." + a).Concat(actions.Select(a => "config.audit.family." + a.Split('.')[0])),
            "audit.action.identity.userDeleted", "audit.action.commands.approved", "audit.action.secrets.denied", "config.audit.family.cluster").ShouldBeEmpty();
    }

    /// <summary>The permissions of commands have the names of the commands, which the check of the type library asks for.</summary>
    [Fact]
    public void UIC_U_132_Every_permission_has_a_label_and_a_description()
    {
        var found = source.Values.Of("Watchpoint.Rights.Internal.Catalogue.CatalogueV1", "code");
        found.Where(f => f.Text is null).Select(f => f.Place).Distinct().ShouldBe(["CommandPermissionGenerator.cs \"commands.\" + path.Value"]);
        Missing("app", found.Select(f => f.Text).OfType<string>().SelectMany(c => new[] { $"rights.permission.{c}.label", $"rights.permission.{c}.description" }),
            "rights.permission.operate.events.export.label", "rights.permission.alarms.view.description").ShouldBeEmpty();
    }

    [Fact]
    public void UIC_U_133_Every_label_message_advice_category_and_metric_of_the_health_page_has_a_text()
    {
        const string Collectors = "Watchpoint.Health.Internal.Collectors.Texts";
        List<Found> found =
        [
            .. source.Values.Of(Collectors, "key"), .. source.Values.Of(Collectors, "rule"),
            .. source.Values.Of("Watchpoint.Health.Contracts.HealthReading", "Category").Select(f => f with { Text = f.Text is null ? null : "health.categories." + f.Text }),
            .. source.Values.Of("Watchpoint.Health.Contracts.MetricReading", "Metric").Select(f => f with { Text = f.Text is null ? null : "health.metrics." + f.Text }),
        ];

        // Two metrics exist once for each member of an enumeration, which the page names as a part of the metric.
        found.Where(f => f.Text is null).Select(f => f.Place).Distinct().Order(StringComparer.Ordinal).ShouldBe(
            ["PlatformCollectors.cs $\"{PipelineSideEffectQueue}.{q.Key}\"", "ServiceCollectors.cs $\"{LicenceUsage}.{q.Quota}\""]);
        var parts = source.Values.Members("Watchpoint.Pipeline.Contracts.SideEffectClass").Select(m => "health.queues." + JsonNamingPolicy.CamelCase.ConvertName(m))
            .Concat(source.Values.Members("Watchpoint.Licensing.Contracts.QuotaName").Select(m => "config.licence.quota." + JsonNamingPolicy.CamelCase.ConvertName(m)));

        // Each text is found twice: as it is given, and with what Texts puts before it.
        Missing("app", found.Select(f => f.Text).OfType<string>().Where(k => k.StartsWith("health.", StringComparison.Ordinal)).Concat(parts),
            "health.items.cpu", "health.messages.databaseUnreachable", "health.recommendations.storage.extend", "health.metrics.node.cpu", "health.categories.node",
            "health.queues.webhook", "config.licence.quota.deviceUnits").ShouldBeEmpty();
    }

    /// <summary>The keys without a text, each with its language. The known ones must be among the keys, so that a search that finds nothing is seen.</summary>
    private static List<string> Missing(string bundle, IEnumerable<string> keys, params string[] known)
    {
        var all = keys.Distinct().Order(StringComparer.Ordinal).ToList();
        known.Except(all).ShouldBeEmpty();
        return [.. _bundles.Where(b => b.Key.Bundle == bundle).SelectMany(b => all.Where(k => !HasText(b.Value, k)).Select(k => $"{b.Key.Language}: {k}"))];
    }

    private static bool HasText(JsonNode bundle, string key) =>
        key.Split('.').Aggregate((JsonNode?)bundle, (node, part) => (node as JsonObject)?[part]) is JsonValue text && !string.IsNullOrWhiteSpace(text.GetValue<string>());

    /// <summary>The form of a code (<c>ErrorCode.Pattern</c>); a class of errors can have other constants.</summary>
    [GeneratedRegex(@"^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*){1,4}$")]
    private static partial Regex Code();
}

/// <summary>The source of the service, read once for the tests that look at it.</summary>
public sealed class SourceValuesFixture
{
    internal SourceValues Values { get; } = new(Directory.EnumerateFiles(Path.Combine(RepositoryPaths.Root, "src", "service"), "*.cs", SearchOption.AllDirectories)
        .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj")).Order(StringComparer.Ordinal));
}
