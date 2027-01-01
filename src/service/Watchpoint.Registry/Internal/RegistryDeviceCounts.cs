using Microsoft.EntityFrameworkCore;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Watchpoint.Registry.Internal.Storage;

namespace Watchpoint.Registry.Internal;

/// <summary>The devices of the database by type.</summary>
internal sealed class RegistryDeviceCounts(IDbContextFactory<RegistryDbContext> dbContextFactory) : IRegistryDeviceCounts
{
    public async Task<IReadOnlyDictionary<TypeRef, int>> CountEnabledAsync(CancellationToken ct)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        var rows = await db.Devices.AsNoTracking().Where(d => d.Enabled && !d.Orphaned).GroupBy(d => new { d.TypeId, d.TypeVersion })
            .Select(g => new { g.Key.TypeId, g.Key.TypeVersion, Count = g.Count() }).ToListAsync(ct);
        return rows.ToDictionary(r => new TypeRef(TypeId.FromTrusted(r.TypeId), SemVersion.Parse(r.TypeVersion).Value), r => r.Count);
    }
}
