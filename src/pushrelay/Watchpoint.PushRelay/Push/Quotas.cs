using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Watchpoint.PushRelay.Storage;

namespace Watchpoint.PushRelay.Push;

/// <summary>How many messages a site sent in a minute or a day, critical ones for themselves.</summary>
internal sealed class QuotaUse
{
    public Guid SiteId { get; init; }

    public bool Critical { get; init; }

    /// <summary>Whether it is the count of a day; else of a minute.</summary>
    public bool Daily { get; init; }

    public DateTimeOffset Since { get; init; }

    public int Used { get; set; }
}

/// <summary>
/// The quotas of a site (spec PSH §3.6). Critical messages have their own, so none of them is refused because of less important ones. They are in
/// the database: the instances count together.
/// </summary>
internal sealed class Quotas(RelayDbContext db, IOptions<RelayOptions> options, TimeProvider time)
{
    /// <returns>How many of the messages the site may send.</returns>
    public async Task<(int Critical, int Others)> TakeAsync(Guid site, int critical, int others, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(6102, hashtext({site.ToString()}))", ct);
        var quota = options.Value.Quota;
        var granted = (await TakeAsync(site, true, critical, quota.CriticalPerMinute, quota.CriticalPerDay, ct), await TakeAsync(site, false, others, quota.PerMinute, quota.PerDay, ct));
        await transaction.CommitAsync(ct);
        return granted;
    }

    private async Task<int> TakeAsync(Guid site, bool critical, int wanted, int perMinute, int perDay, CancellationToken ct)
    {
        if (wanted == 0)
        {
            return 0;
        }

        var now = time.GetUtcNow().UtcDateTime;
        DateTimeOffset day = new(now.Date, TimeSpan.Zero), minute = day.AddMinutes(Math.Floor(now.TimeOfDay.TotalMinutes));
        var inMinute = await UsedAsync(site, critical, false, minute, ct);
        var inDay = await UsedAsync(site, critical, true, day, ct);
        var granted = Math.Max(0, Math.Min(wanted, Math.Min(perMinute - inMinute, perDay - inDay)));
        if (granted > 0)
        {
            await AddAsync(site, critical, false, minute, granted, ct);
            await AddAsync(site, critical, true, day, granted, ct);
        }

        return granted;
    }

    private Task<int> UsedAsync(Guid site, bool critical, bool daily, DateTimeOffset since, CancellationToken ct) =>
        db.QuotaUses.Where(u => u.SiteId == site && u.Critical == critical && u.Daily == daily && u.Since == since).Select(u => u.Used).SingleOrDefaultAsync(ct);

    private Task<int> AddAsync(Guid site, bool critical, bool daily, DateTimeOffset since, int count, CancellationToken ct) => db.Database.ExecuteSqlAsync(
        $"""
        INSERT INTO relay.quota_uses (site_id, critical, daily, since, used) VALUES ({site}, {critical}, {daily}, {since}, {count})
        ON CONFLICT (site_id, critical, daily, since) DO UPDATE SET used = quota_uses.used + excluded.used
        """,
        ct);
}
