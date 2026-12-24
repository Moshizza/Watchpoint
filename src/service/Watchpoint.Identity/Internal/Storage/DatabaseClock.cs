using Microsoft.EntityFrameworkCore;

namespace Watchpoint.Identity.Internal.Storage;

/// <summary>
/// The clock of the database: the one clock all nodes of a cluster share, for times that one node writes and another compares
/// (spec IDN §6.2).
/// </summary>
internal interface IDatabaseClock
{
    /// <summary>The time of the database.</summary>
    /// <param name="db">An open context.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The time.</returns>
    Task<DateTimeOffset> NowAsync(IdentityDbContext db, CancellationToken ct);
}

/// <inheritdoc />
internal sealed class DatabaseClock : IDatabaseClock
{
    public Task<DateTimeOffset> NowAsync(IdentityDbContext db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<DateTimeOffset>("SELECT CURRENT_TIMESTAMP AS \"Value\"").SingleAsync(ct);
}
