using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Watchpoint.Registry.Internal.Storage;

namespace Watchpoint.Registry.Internal;

/// <summary>The rows of <c>discovered_items</c> by key (spec REG §8).</summary>
internal sealed class DiscoveredDevices(IDbContextFactory<RegistryDbContext> dbContextFactory) : IDiscoveredDevices
{
    public async Task<IReadOnlyDictionary<DiscoveredKey, DiscoveredItem>> FindAsync(IReadOnlyCollection<DiscoveredKey> keys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var found = new Dictionary<DiscoveredKey, DiscoveredItem>();
        if (keys.Count == 0)
        {
            return found;
        }

        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        foreach (var (connection, natives) in ByConnection(keys))
        {
            foreach (var record in await db.DiscoveredItems.AsNoTracking().Where(d => d.ConnectionId == connection && natives.Contains(d.NativeId)).ToListAsync(ct))
            {
                Add(found, record);
            }
        }

        return found;
    }

    public async Task<IReadOnlyDictionary<DiscoveredKey, DiscoveredItem>> TakeAsync(IReadOnlyCollection<DiscoveredKey> keys, DbConnection connection, DbTransaction transaction,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        var found = new Dictionary<DiscoveredKey, DiscoveredItem>();
        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct);
        foreach (var (id, natives) in ByConnection(keys))
        {
            // Always in the same order: two transactions never wait for each other.
            var records = await db.DiscoveredItems
                .FromSql($"SELECT * FROM wp_registry.discovered_items WHERE connection_id = {id} AND native_id = ANY({natives}) ORDER BY native_id FOR UPDATE")
                .AsTracking().ToListAsync(ct);
            foreach (var record in records)
            {
                Add(found, record);
                record.Status = "imported";
            }
        }

        await db.SaveChangesAsync(ct);
        return found;
    }

    /// <summary>A row as the contract gives it.</summary>
    internal static DiscoveredItem ToItem(DiscoveredItemRecord r) => new(
        ConnectionId.From(r.ConnectionId),
        r.NativeId,
        r.Kind,
        r.ServerNativeId,
        r.ParentNativeId,
        new TypeRef(TypeId.FromTrusted(r.TypeId), SemVersion.Parse(r.TypeVersion).Value),
        r.VendorName,
        JsonSerializer.Deserialize<Dictionary<string, WpValue>>(r.VendorAttributes) ?? [],
        Enum.Parse<DiscoveredStatus>(r.Status, ignoreCase: true),
        r.FirstSeen,
        r.LastSeen);

    private static IEnumerable<(Guid Connection, string[] NativeIds)> ByConnection(IEnumerable<DiscoveredKey> keys) =>
        keys.GroupBy(k => k.Connection.Value).OrderBy(g => g.Key).Select(g => (g.Key, g.Select(k => k.NativeId).Distinct(StringComparer.Ordinal).ToArray()));

    private static void Add(Dictionary<DiscoveredKey, DiscoveredItem> found, DiscoveredItemRecord record)
    {
        var item = ToItem(record);
        found[new DiscoveredKey(item.ConnectionId, item.NativeId)] = item;
    }
}
