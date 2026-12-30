using Watchpoint.Configuration.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Configuration.Adapters;

/// <summary>
/// The rule of <c>integrations.connection</c> beyond its schema (spec IRT §7.1): a connection that keeps servers is not deleted. The draft says so with
/// the number of devices before it is published; the publish asks again in its transaction.
/// </summary>
internal sealed class ConnectionRules(IRegistryReader registry)
{
    public async ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct)
    {
        if (entry.Operation != EntryOperation.Delete)
        {
            return [];
        }

        var kept = new List<ServerId>();
        foreach (var server in registry.GetServersOfConnection(ConnectionId.From(entry.Ref.Id)))
        {
            if ((await draft.GetAsync(new ConfigObjectRef("registry.server", server.Id.Value), ct).ConfigureAwait(false)).Source != DraftObjectSource.Deleted)
            {
                kept.Add(server.Id);
            }
        }

        if (kept.Count == 0)
        {
            return [];
        }

        var devices = registry.QueryDevices(new DeviceQuery(Servers: kept), new PageRequest(int.MaxValue)).Items.Count;
        return [new Problem(ProblemSeverity.Error, IntegrationErrors.ConnectionNotEmpty,
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["servers"] = kept.Count, ["devices"] = devices }, entry.Ref, null, [])];
    }
}
