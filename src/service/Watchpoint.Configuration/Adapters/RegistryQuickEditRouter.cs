using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Configuration.Adapters;

/// <summary>
/// Routes <c>PATCH /devices/{id}</c> through the quick edit (spec CFG §6.4): the patch is applied to the live device document,
/// which becomes an update entry of a hidden draft, published at once (a version of the configuration) unless approval is required.
/// </summary>
/// <param name="registry">The live registry.</param>
/// <param name="quickEdit">The quick edit.</param>
public sealed class RegistryQuickEditRouter(IRegistryReader registry, IQuickEdit quickEdit) : IRegistryQuickEditRouter
{
    private const string DeviceType = "registry.device";

    /// <inheritdoc />
    public async Task<RegistryQuickEditResult> PatchDeviceAsync(DeviceId id, DevicePatch patch, long? expectedVersion, UserId actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(patch);
        if (patch.AttributesMerge.IsSpecified)
        {
            return RegistryQuickEditResult.NotHandled; // attributes are not part of the configuration document
        }

        if (RegistryDocuments.Load(registry, DeviceType, id.Value) is not { } live)
        {
            return new RegistryQuickEditResult(true, Error: RegistryErrors.DeviceNotFound(id.Value.ToString("D")));
        }

        if (expectedVersion is { } expected && expected != live.Version)
        {
            return new RegistryQuickEditResult(true, Error: ConfigurationErrors.VersionConflict(expected, live.Version));
        }

        var document = JsonNode.Parse(live.Content.GetRawText())!.AsObject();
        Apply(document, patch);
        var request = new EntryRequest(live.Ref, EntryOperation.Update, live.Version, Internal.NodeJson.ToElement(document));
        var outcome = await quickEdit.ApplyAsync([request], actor, comment: null, ct).ConfigureAwait(false);
        if (!outcome.TryGetValue(out var result, out var error))
        {
            return new RegistryQuickEditResult(true, Error: error);
        }

        return result.Status switch
        {
            QuickEditStatus.Published => new RegistryQuickEditResult(true),
            QuickEditStatus.AwaitingApproval => new RegistryQuickEditResult(true, AwaitingApproval: true, DraftId: result.Draft.Value),
            _ => new RegistryQuickEditResult(true, Error: Error.Create(ErrorKind.Unprocessable, ConfigurationErrors.PublishInvalid,
                ("problems", result.Problems.Count), ("code", result.Problems.Count > 0 ? result.Problems[0].Code : null))),
        };
    }

    private static void Apply(JsonObject document, DevicePatch patch)
    {
        if (patch.CustomFieldsMerge.IsSpecified)
        {
            var fields = document["customFields"]!.AsObject();
            foreach (var (key, value) in patch.CustomFieldsMerge.Value!)
            {
                fields.Remove(key);
                if (!value.IsNull)
                {
                    fields[key] = JsonSerializer.SerializeToNode(value);
                }
            }
        }

        if (patch.GeometryMerge.IsSpecified)
        {
            document["geometry"] = RegistryDocuments.GeometryJson(patch.GeometryMerge.Value?.ApplyTo(RegistryDocuments.GeometryOf(document)));
        }

        if (patch.Name.IsSpecified)
        {
            document.Remove("name");
            if (patch.Name.Value is { } name)
            {
                var o = new JsonObject { ["default"] = name.Default };
                if (name.Translations.Count > 0)
                {
                    o["translations"] = new JsonObject([.. name.Translations.OrderBy(t => t.Key, StringComparer.Ordinal)
                        .Select(t => KeyValuePair.Create(t.Key, (JsonNode?)t.Value))]);
                }

                document["name"] = o;
            }
        }

        if (patch.Location.IsSpecified)
        {
            document["locationId"] = patch.Location.Value.Value.ToString("D");
        }

        if (patch.TagsSet.IsSpecified || patch.TagsAdd is not null || patch.TagsRemove is not null)
        {
            var tags = patch.TagsSet.IsSpecified
                ? [.. patch.TagsSet.Value!.Select(t => t.Value.ToString("D"))]
                : (document["tags"] as JsonArray)?.Select(t => t!.GetValue<string>()).ToList() ?? [];
            foreach (var add in patch.TagsAdd ?? [])
            {
                if (!tags.Contains(add.Value.ToString("D"), StringComparer.Ordinal))
                {
                    tags.Add(add.Value.ToString("D"));
                }
            }

            var removed = (patch.TagsRemove ?? []).Select(t => t.Value.ToString("D")).ToHashSet(StringComparer.Ordinal);
            document["tags"] = new JsonArray([.. tags.Where(t => !removed.Contains(t)).Select(t => (JsonNode)t)]);
        }

        if (patch.Enabled.IsSpecified)
        {
            document["enabled"] = patch.Enabled.Value;
        }

        if (patch.Maintenance.IsSpecified)
        {
            document["maintenance"] = patch.Maintenance.Value;
        }
    }
}
