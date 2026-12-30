using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Validation;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Configuration.Adapters;

/// <summary>
/// What names the servers and devices of a connection (spec IRT §7.1): rules, plans, automations and the like, also those that only point at them
/// (soft references). The registry's own objects are left out: they go too, or are the devices themselves.
/// </summary>
internal sealed class ConnectionUsesFinder(IConfigObjectTypeRegistry types, IConfigurationAuthorizer authorizer) : IConnectionUses
{
    public async Task<ConnectionUses> FindAsync(IReadOnlyCollection<ServerId> servers, IReadOnlyCollection<DeviceId> devices, UserId reader, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(servers);
        ArgumentNullException.ThrowIfNull(devices);
        var targets = servers.Select(s => new ConfigObjectRef("registry.server", s.Value)).Concat(devices.Select(d => new ConfigObjectRef("registry.device", d.Value))).ToHashSet();
        var count = 0;
        var shown = new List<ConnectionUse>();
        foreach (var type in types.All.Where(t => t.Module is not ("Registry" or "Integrations")))
        {
            var view = type.PermissionFor(ConfigAccess.View);
            await foreach (var document in type.ListAsync(new ConfigListQuery(), ct).ConfigureAwait(false))
            {
                if (!type.GetReferences(document.Content).Concat(type.GetSoftReferences(document.Content)).Any(targets.Contains))
                {
                    continue;
                }

                count++;
                if (shown.Count < IConnectionUses.MaxShown && await authorizer.IsAllowedAsync(reader, view, document.Ref, document, ct).ConfigureAwait(false))
                {
                    shown.Add(new ConnectionUse(type.Type, document.Ref.Id, DraftView.NameOf(document)));
                }
            }
        }

        return new ConnectionUses(count, shown);
    }
}
