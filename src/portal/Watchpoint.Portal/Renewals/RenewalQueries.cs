using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Sites;
using Watchpoint.Portal.Storage;

namespace Watchpoint.Portal.Renewals;

internal static class RenewalQueries
{
    /// <summary>The steps before the end at which people are reminded, the last one first.</summary>
    public static IReadOnlyList<int> Steps { get; } = [7, 30, 90];

    /// <summary>The licence that each installation has now: its newest, unless it was taken back.</summary>
    public static IQueryable<IssuedLicence> CurrentLicences(this PortalDbContext db) => db.Licences
        .Where(l => l.RevokedAt == null && !db.Licences.Any(newer => newer.InstallationId == l.InstallationId && newer.Version > l.Version));

    /// <summary>Those of them that a customer pays for and that end from today until that many days from now.</summary>
    public static IQueryable<IssuedLicence> EndingLicences(this PortalDbContext db, DateOnly today, int days)
    {
        var last = today.AddDays(days);
        return db.CurrentLicences().Where(l => (l.Model == LicenceModelKind.Perpetual || l.Model == LicenceModelKind.Subscription) && l.Until >= today && l.Until <= last);
    }
}
