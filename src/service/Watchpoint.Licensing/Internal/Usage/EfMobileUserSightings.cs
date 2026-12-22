using Microsoft.EntityFrameworkCore;
using Watchpoint.Kernel.Ids;
using Watchpoint.Licensing.Internal.Storage;

namespace Watchpoint.Licensing.Internal.UsageCalculation;

/// <summary>
/// <see cref="IMobileUserSightings"/> backed by <see cref="LicensingDbContext"/>'s <c>mobile_sightings</c> table
/// (spec LIC §6). <see cref="UsageCalculator"/> calls <see cref="RecordSeen"/> synchronously from <c>Compute</c>,
/// so writes are applied and saved immediately rather than batched.
/// </summary>
/// <param name="dbFactory">Factory for the licensing database context.</param>
internal sealed class EfMobileUserSightings(IDbContextFactory<LicensingDbContext> dbFactory) : IMobileUserSightings
{
    /// <inheritdoc />
    public void RecordSeen(UserId user, DateTimeOffset at)
    {
        using var db = dbFactory.CreateDbContext();
        var id = user.Value;
        var existing = db.MobileSightings.AsTracking().FirstOrDefault(s => s.UserId == id);
        if (existing is null)
        {
            db.MobileSightings.Add(new MobileSightingRecord { UserId = id, LastSeenAt = at });
        }
        else if (at > existing.LastSeenAt)
        {
            existing.LastSeenAt = at;
        }

        db.SaveChanges();
    }

    /// <inheritdoc />
    public int CountSince(DateTimeOffset since)
    {
        using var db = dbFactory.CreateDbContext();
        return db.MobileSightings.Count(s => s.LastSeenAt >= since);
    }
}
