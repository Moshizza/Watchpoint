using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Publish;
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
/// <param name="types">The object types.</param>
/// <param name="authorizer">The rights check.</param>
/// <param name="approval">Which types need approval.</param>
/// <param name="logger">The logger.</param>
/// <param name="audit">The audit.</param>
public sealed class RegistryQuickEditRouter(
    IRegistryReader registry, IQuickEdit quickEdit, IConfigObjectTypeRegistry types, IConfigurationAuthorizer authorizer, IApprovalPolicy approval,
    ILogger<RegistryQuickEditRouter> logger, IConfigAudit? audit = null) : IRegistryQuickEditRouter
{
    private const string DeviceType = "registry.device";

    /// <inheritdoc />
    public async Task<RegistryQuickEditResult> PatchDeviceAsync(DeviceId id, DevicePatch patch, long? expectedVersion, UserId actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(patch);
        if (patch.CustomFieldsMerge.IsSpecified || patch.GeometryMerge.IsSpecified)
        {
            return RegistryQuickEditResult.NotHandled; // not in the configuration document until T3.12c: written like a batch, with its rules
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

    /// <inheritdoc />
    public async Task<Error?> RefuseBatchAsync(RegistryChangeBatch batch, UserId actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(batch);
        List<string> touched = [.. batch.Changes.Select(c => RefOf(c).Type).Distinct(StringComparer.Ordinal)];
        foreach (var name in touched)
        {
            if (types.Find(name)?.PermissionFor(ConfigAccess.Publish) is { } publish && !await authorizer.IsAllowedAsync(actor, publish, null, ct).ConfigureAwait(false))
            {
                return ConfigurationErrors.Forbidden(publish.Value);
            }
        }

        List<string> second = [.. touched.Where(t => approval.RequiresApproval([t]))];
        return second.Count == 0 ? null : Error.Create(ErrorKind.Forbidden, ConfigurationErrors.ApprovalRequired, ("types", second));
    }

    /// <inheritdoc />
    public Task BatchAppliedAsync(RegistryChangeBatch batch, UserId actor, string? comment)
    {
        ArgumentNullException.ThrowIfNull(batch);
        List<ConfigObjectRef> objects = [.. batch.Changes.Select(RefOf).Distinct()];
        return audit.RecordAsync(logger, "config.changedDirectly", objects.Count > 0 ? objects[0].Id : Guid.Empty, a => a.ChangedDirectlyAsync(actor, objects, comment, CancellationToken.None));
    }

    private static ConfigObjectRef RefOf(RegistryChange change) => change switch
    {
        RegistryChange.UpdateSite c => new("registry.site", c.Site.Id.Value),
        RegistryChange.UpsertLocation c => new("registry.location", c.Location.Id.Value),
        RegistryChange.DeleteLocation c => new("registry.location", c.Id.Value),
        RegistryChange.UpsertTag c => new("registry.tag", c.Tag.Id.Value),
        RegistryChange.DeleteTag c => new("registry.tag", c.Id.Value),
        RegistryChange.UpsertTagFamily c => new("registry.tagFamily", c.Family.Id.Value),
        RegistryChange.DeleteTagFamily c => new("registry.tagFamily", c.Id.Value),
        RegistryChange.UpsertServer c => new("registry.server", c.Server.Id.Value),
        RegistryChange.DeleteServer c => new("registry.server", c.Id.Value),
        RegistryChange.UpsertDevice c => new(DeviceType, c.Device.Id.Value),
        RegistryChange.PatchDevice c => new(DeviceType, c.Id.Value),
        RegistryChange.DeleteDevice c => new(DeviceType, c.Id.Value),
        RegistryChange.UpsertLink c => new("registry.link", c.Link.Id.Value),
        RegistryChange.DeleteLink c => new("registry.link", c.Id.Value),
        RegistryChange.UpsertCustomField c => new("registry.customField", c.Definition.Id.Value),
        RegistryChange.DeleteCustomField c => new("registry.customField", c.Id.Value),
        _ => throw new InvalidOperationException("Unknown registry change " + change.GetType().Name),
    };

    private static void Apply(JsonObject document, DevicePatch patch)
    {
        if (patch.AttributesMerge.IsSpecified)
        {
            var attributes = document["attributes"] as JsonObject ?? [];
            foreach (var (key, value) in patch.AttributesMerge.Value!)
            {
                attributes.Remove(key);
                if (!value.IsNull)
                {
                    attributes[key] = JsonSerializer.SerializeToNode(value);
                }
            }

            document["attributes"] = attributes.Parent is null ? attributes : attributes.DeepClone();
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
