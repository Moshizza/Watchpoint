using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Licensing.Internal.UsageCalculation;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;

namespace Watchpoint.Licensing.Internal.Enforcement;

/// <summary>
/// The licence hook of the configuration (spec LIC §10, CFG §5): asked when a draft is validated, which the publish does
/// again inside its transaction, so it compares with what is live then. Restricted configures nothing new and keeps what
/// keeps the site secure, legal, reachable and recoverable; over quota refuses only what raises the count.
/// </summary>
internal sealed class PublishGuard(
    LicenceGuard guard,
    UsageCalculator usage,
    IDeviceLicenceClassResolver classes,
    Func<IVersionService?> versions,
    SecondCount? second = null) : ILicenceProjection
{
    internal const string Device = "registry.device";

    // Who is notified, who may do what, how long data is kept.
    private static readonly string[] _alwaysOpen = ["identity.", "rights.", "notifications.", "history.", "scheduling."];

    public async ValueTask<IReadOnlyList<Problem>> ProjectAsync(IReadOnlyList<DraftEntry> entries, IDraftView view, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(view);
        if (guard.Known is null || await UndoesTheLastVersionAsync(view, ct).ConfigureAwait(false))
        {
            return [];
        }

        List<Problem> problems = [];
        if (guard.Closed)
        {
            foreach (var entry in entries)
            {
                if (!await PassesAsync(entry, view, ct).ConfigureAwait(false))
                {
                    problems.Add(new Problem(ProblemSeverity.Error, ConfigurationErrors.LicenceRestricted,
                        new Dictionary<string, object?>(), entry.Ref, null, []));
                }
            }
        }

        if (guard.DeviceUnitLimit is { } limit)
        {
            var added = await AddedUnitsAsync(entries, view, ct).ConfigureAwait(false);
            if (added > 0)
            {
                // Another node may have published what this one does not have in memory yet.
                var used = (await usage.ComputeAsync(ct).ConfigureAwait(false)).DeviceUnits;
                var projected = (second is null ? used : Math.Max(used, await second.DeviceUnitsAsync(ct).ConfigureAwait(false))) + added;
                if (projected > limit)
                {
                    problems.Add(new Problem(ProblemSeverity.Error, ConfigurationErrors.LicenceQuotaExceeded,
                        new Dictionary<string, object?> { ["allowed"] = limit, ["projected"] = projected, ["unit"] = "deviceUnits" }, null, null, []));
                }
            }
        }

        return problems;
    }

    private async ValueTask<bool> UndoesTheLastVersionAsync(IDraftView view, CancellationToken ct)
    {
        if (view.UndoesVersion is not { } undone || versions() is not { } service)
        {
            return false;
        }

        var latest = await service.ListAsync(new VersionQuery(), new PageRequest(1), ct).ConfigureAwait(false);
        return latest.Items.Count > 0 && latest.Items[0].Version == undone;
    }

    private static async ValueTask<bool> PassesAsync(DraftEntry entry, IDraftView view, CancellationToken ct)
    {
        var type = entry.Ref.Type;
        if (entry.Operation == EntryOperation.Delete || _alwaysOpen.Any(open => type.StartsWith(open, StringComparison.Ordinal)))
        {
            return true;
        }

        if (entry.Operation != EntryOperation.Update || entry.Content is not { } content
            || await view.GetLiveAsync(entry.Ref, ct).ConfigureAwait(false) is not { } live)
        {
            return false;
        }

        return type switch
        {
            // A changed address or password must never stop supervision because of a licence.
            "integrations.connection" => true,
            // Switched off for a repair, it must come back on: a licence never leaves a device or a rule unsupervised.
            "registry.device" => OnlySwitches(live.Content, content),
            "alarms.rule" => OnlySwitches(live.Content, content) || SwitchesOff(live.Content, content)
                || Same(Without(live.Content, Recipients), Without(content, Recipients)),
            _ => SwitchesOff(live.Content, content),
        };
    }

    private static bool SwitchesOff(JsonElement live, JsonElement next) =>
        !Enabled(next) && Same(Without(live, o => o.Remove("enabled")), Without(next, o => o.Remove("enabled")));

    private static bool OnlySwitches(JsonElement live, JsonElement next) => Same(Without(live, Switches), Without(next, Switches));

    private static void Switches(JsonObject document)
    {
        document.Remove("enabled");
        document.Remove("maintenance");
    }

    private static bool Enabled(JsonElement content) =>
        !content.TryGetProperty("enabled", out var enabled) || enabled.ValueKind != JsonValueKind.False;

    // Who an alarm rule notifies: the recipients of its notify actions and the groups of its escalation steps.
    private static void Recipients(JsonObject rule)
    {
        foreach (var action in (rule["actions"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            (action["parameters"] as JsonObject)?.Remove("recipients");
        }

        foreach (var step in (rule["escalation"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            step.Remove("notifyGroups");
        }
    }

    private static JsonNode? Without(JsonElement content, Action<JsonObject> remove)
    {
        var node = JsonNode.Parse(content.GetRawText());
        if (node is JsonObject document)
        {
            remove(document);
        }

        return node;
    }

    private static bool Same(JsonNode? a, JsonNode? b) => JsonNode.DeepEquals(a, b);

    private async ValueTask<decimal> AddedUnitsAsync(IReadOnlyList<DraftEntry> entries, IDraftView view, CancellationToken ct)
    {
        var added = 0m;
        foreach (var entry in entries.Where(e => e.Ref.Type == Device))
        {
            var before = entry.Operation == EntryOperation.Create ? null : await view.GetLiveAsync(entry.Ref, ct).ConfigureAwait(false);
            added += Units(entry.Operation == EntryOperation.Delete ? null : entry.Content, classes) - Units(before?.Content, classes);
        }

        return added;
    }

    internal static decimal Units(JsonElement? device, IDeviceLicenceClassResolver classes) =>
        device is { } content && Enabled(content) && TypeOf(content) is { } type && classes.Resolve(type) is { } licenceClass
            ? Forecast.Weight(licenceClass)
            : 0m;

    // A device document names its type as "id@version".
    private static TypeRef? TypeOf(JsonElement content)
    {
        if (!content.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() is not { } text)
        {
            return null;
        }

        var at = text.LastIndexOf('@');
        return at > 0 && SemVersion.Parse(text[(at + 1)..]).TryGetValue(out var version, out _)
            ? new TypeRef(TypeId.FromTrusted(text[..at]), version)
            : null;
    }
}
