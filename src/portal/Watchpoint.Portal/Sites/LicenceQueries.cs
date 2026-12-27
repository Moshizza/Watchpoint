using Watchpoint.Portal.Storage;

namespace Watchpoint.Portal.Sites;

internal static class LicenceQueries
{
    /// <summary>
    /// The newest licence of each installation, also when it was taken back. An installation keeps its first number for ever (spec LPT §7),
    /// so the highest version is the newest, and there is one.
    /// </summary>
    public static IQueryable<IssuedLicence> NewestLicences(this PortalDbContext db) =>
        db.Licences.Where(l => !db.Licences.Any(newer => newer.InstallationId == l.InstallationId && newer.Version > l.Version));
}
