using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Kernel.Ids;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Scripting.Internal.Storage;

/// <summary>A script defines devices only while it is published (REG §6 step 1b): asked in the transaction that writes them.</summary>
internal sealed class StoredScriptCheck(IDbContextFactory<ScriptingDbContext> factory) : IRegistryConnectionCheck
{
    public bool Answers(string origin) => ScriptServers.OwnerOf(origin) is not null;

    public async Task<ConnectionId?> FindMissingAsync(IReadOnlyCollection<ConnectionId> ids, DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
        var wanted = ids.Select(i => i.Value).ToArray();
        var stored = await db.Scripts.Where(s => wanted.Contains(s.Id)).Select(s => s.Id).ToListAsync(ct).ConfigureAwait(false);
        return ids.Where(i => !stored.Contains(i.Value)).Select(i => (ConnectionId?)i).FirstOrDefault();
    }
}
