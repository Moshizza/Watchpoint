using Microsoft.EntityFrameworkCore;
using Watchpoint.Kernel.Ids;
using Watchpoint.Licensing.Internal.Storage;

namespace Watchpoint.Licensing.Internal.UsageCalculation;

/// <summary>
/// <see cref="IMobileUserSightings"/> backed by <see cref="LicensingDbContext"/>'s <c>mobile_sightings</c> table
/// (spec LIC §6). <see cref="UsageCalculator"/> calls <see cref="RecordSeenAsync"/> while it computes,
/// so writes are applied and saved immediately rather than batched.
/// </summary>
/// <param name="dbFactory">Factory for the licensing database context.</param>
internal sealed class EfMobileUserSightings(IDbContextFactory<LicensingDbContext> dbFactory) : IMobileUserSightings
{
    /// <inheritdoc />
    public async Task RecordSeenAsync(UserId user, DateTimeOffset at, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var id = user.Value;
        var existing = await db.MobileSightings.AsTracking().FirstOrDefaultAsync(s => s.UserId == id, ct).ConfigureAwait(false);
        if (existing is null)
        {
            db.MobileSightings.Add(new MobileSightingRecord { UserId = id, LastSeenAt = at });
        }
        else if (at > existing.LastSeenAt)
        {
            existing.LastSeenAt = at;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> SeenSinceAsync(DateTimeOffset since, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.MobileSightings.Where(s => s.LastSeenAt >= since).Select(s => s.UserId).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task CorrectAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.MobileSightings.Where(s => s.LastSeenAt > now).ExecuteUpdateAsync(set => set.SetProperty(s => s.LastSeenAt, now), ct).ConfigureAwait(false);
    }
}
