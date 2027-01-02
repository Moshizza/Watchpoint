using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Validation;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Configuration.Adapters;

/// <summary>
/// A script is not deleted while something names a device it defines, for they go with it (spec SCR §8 <i>Virtual devices</i>): rules, automations and the like, and synoptics, which
/// only point at devices. What the same draft deletes or changes is taken as it will be.
/// </summary>
internal sealed class ScriptDeviceRules(IRegistryReader registry, IConfigObjectTypeRegistry types)
{
    /// <summary>The object type it is for.</summary>
    public const string Type = "scripts.script";

    /// <summary>The code of the refusal (SCR §13).</summary>
    public const string InUse = "scr.virtual.in_use";

    public async ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct)
    {
        if (entry.Operation != EntryOperation.Delete)
        {
            return [];
        }

        var servers = registry.GetServersOfConnection(ConnectionId.From(entry.Ref.Id)).Where(ScriptServers.Is).Select(s => s.Id).ToList();
        if (servers.Count == 0)
        {
            return [];
        }

        var going = servers.Select(s => new ConfigObjectRef("registry.server", s.Value))
            .Concat(registry.QueryDevices(new DeviceQuery(Servers: servers), new PageRequest(int.MaxValue)).Items.Select(d => new ConfigObjectRef("registry.device", d.Id.Value))).ToHashSet();
        var entries = draft.Entries.ToDictionary(e => e.Ref);
        List<ObjectUse> uses = [];
        foreach (var type in types.All.Where(t => t.Module != "Registry"))
        {
            await foreach (var document in type.ListAsync(new ConfigListQuery(), ct).ConfigureAwait(false))
            {
                if (!entries.ContainsKey(document.Ref))
                {
                    Look(type, document);
                }
            }

            foreach (var changed in entries.Values.Where(e => e.Ref.Type == type.Type && e.Operation != EntryOperation.Delete && e.Content is { ValueKind: JsonValueKind.Object }))
            {
                Look(type, new ConfigDocument(changed.Ref, 0, changed.Content!.Value));
            }
        }

        return uses.Count == 0 ? [] : [ObjectsInUse.Problem(InUse, null, [.. uses.OrderBy(u => u.Kind, StringComparer.Ordinal).ThenBy(u => u.Id)])];

        void Look(IConfigurableObjectType type, ConfigDocument document)
        {
            if (type.GetReferences(document.Content).Concat(type.GetSoftReferences(document.Content)).Any(going.Contains))
            {
                uses.Add(new ObjectUse(type.Type, document.Ref.Id, DraftView.NameOf(document), type.PermissionFor(ConfigAccess.View).Value));
            }
        }
    }
}
