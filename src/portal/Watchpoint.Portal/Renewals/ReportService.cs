using Microsoft.EntityFrameworkCore;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Requests;
using Watchpoint.Portal.Storage;

namespace Watchpoint.Portal.Renewals;

/// <summary>A site whose subscription or support ends soon. <paramref name="Waiting"/>: a request of the site waits for the team already.</summary>
internal sealed record RenewalRow(
    string InstallationId, string SiteName, Guid CustomerId, string CustomerName, string LicenceId, string Edition, LicenceModelKind Model, DateOnly Until, bool Waiting);

/// <summary><paramref name="Sites"/>: how many have a licence that is in use now.</summary>
internal sealed record ReportView(
    int Sites, IReadOnlyList<ReportShare> Editions, IReadOnlyList<ReportShare> Versions, IReadOnlyList<ReportShare> Countries, IReadOnlyList<RenewalCount> Renewals, IReadOnlyList<MonthView> Months);

/// <summary><paramref name="Name"/> is missing for sites that do not say it.</summary>
internal sealed record ReportShare(string? Name, int Sites);

/// <summary>How many sites end within that many days.</summary>
internal sealed record RenewalCount(int Days, int Sites);

/// <summary>The requests that came in a month (UTC), how many were approved or refused, and the median of the hours until that.</summary>
internal sealed record MonthView(DateOnly Month, int Received, int Approved, int Refused, double? MedianHours);

/// <summary>The figures for the staff (spec LPT §9.2).</summary>
internal sealed class ReportService(PortalDbContext db, TimeProvider time)
{
    private const int PageSize = 100;
    private const int Months = 12;

    private DateOnly Today => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);

    /// <summary>The sites that end within some days, the next one first.</summary>
    public async Task<IReadOnlyList<RenewalRow>> RenewalsAsync(int days, string? after, CancellationToken ct)
    {
        var ending = db.EndingLicences(Today, days);
        var last = await ending.Where(l => l.InstallationId == after).Select(l => (DateOnly?)l.Until).SingleOrDefaultAsync(ct);
        return await (
            from licence in ending
            join site in db.Installations on licence.InstallationId equals site.Id
            join customer in db.Organisations on site.CustomerId equals customer.Id
            where last == null || licence.Until > last || (licence.Until == last && EF.Functions.Collate(site.Id, "C").CompareTo(after) > 0)
            orderby licence.Until, EF.Functions.Collate(site.Id, "C")
            select new RenewalRow(
                site.Id, site.Name, customer.Id, customer.Name, licence.LicenceId, licence.Edition, licence.Model, licence.Until,
                db.Requests.Any(r => r.InstallationId == site.Id && RequestStates.Waiting.Contains(r.Status)))).Take(PageSize).ToListAsync(ct);
    }

    public async Task<ReportView> ReportAsync(CancellationToken ct)
    {
        var today = Today;
        var used = from licence in db.CurrentLicences()
                   where licence.Model == LicenceModelKind.Perpetual || licence.Until >= today
                   join site in db.Installations on licence.InstallationId equals site.Id
                   select new { licence.Edition, site.WatchpointVersion, site.Country };
        var editions = await used.GroupBy(s => s.Edition).Select(g => new { g.Key, Sites = g.Count() }).ToListAsync(ct);
        var versions = await used.GroupBy(s => s.WatchpointVersion).Select(g => new { g.Key, Sites = g.Count() }).ToListAsync(ct);
        var countries = await used.GroupBy(s => s.Country).Select(g => new { g.Key, Sites = g.Count() }).ToListAsync(ct);
        var renewals = new List<RenewalCount>();
        foreach (var days in RenewalQueries.Steps)
        {
            renewals.Add(new(days, await db.EndingLicences(today, days).CountAsync(ct)));
        }

        // A month without requests is there too.
        var first = new DateOnly(today.Year, today.Month, 1).AddMonths(1 - Months);
        var start = new DateTimeOffset(first, TimeOnly.MinValue, TimeSpan.Zero);
        var months = (await db.Database.SqlQuery<MonthView>(
            $"""
            SELECT date_trunc('month', received_at AT TIME ZONE 'UTC')::date AS month,
                   count(*)::int AS received,
                   (count(*) FILTER (WHERE status IN ('Approved', 'Issued')))::int AS approved,
                   (count(*) FILTER (WHERE status IN ('Rejected', 'NeedsCorrection')))::int AS refused,
                   percentile_cont(0.5) WITHIN GROUP (ORDER BY extract(epoch FROM decided_at - received_at) / 3600.0) AS median_hours
            FROM portal.requests WHERE received_at >= {start} GROUP BY 1
            """).ToListAsync(ct)).ToDictionary(m => m.Month);
        return new ReportView(
            editions.Sum(e => e.Sites), Sorted(editions.Select(e => new ReportShare(e.Key, e.Sites))), Sorted(versions.Select(v => new ReportShare(v.Key, v.Sites))),
            Sorted(countries.Select(c => new ReportShare(c.Key, c.Sites))), renewals,
            [.. Enumerable.Range(0, Months).Select(i => first.AddMonths(i)).Select(month => months.GetValueOrDefault(month) ?? new MonthView(month, 0, 0, 0, null))]);
    }

    private static List<ReportShare> Sorted(IEnumerable<ReportShare> shares) => [.. shares.OrderByDescending(s => s.Sites).ThenBy(s => s.Name, StringComparer.Ordinal)];
}
