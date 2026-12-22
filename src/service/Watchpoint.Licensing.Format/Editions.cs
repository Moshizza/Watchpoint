namespace Watchpoint.Licensing.Format;

/// <summary>
/// The defaults of a known edition name (spec LIC §4): quotas and included feature/option keys when the payload
/// does not override them. An unknown edition name has no defaults (all quotas <see langword="null"/>, no
/// included features); the payload's explicit values still apply.
/// </summary>
/// <param name="Name">The edition name, as it appears in the payload's <c>edition</c> field.</param>
/// <param name="Quotas">The default quotas.</param>
/// <param name="IncludedFeatures">The feature/option keys included by default.</param>
public sealed record EditionDefaults(string Name, LicenceQuotas Quotas, IReadOnlyList<string> IncludedFeatures);

/// <summary>Known edition defaults and the override rule (spec LIC §4: "explicit quotas in the payload override them").</summary>
public static class Editions
{
    /// <summary>The known editions, keyed by name.</summary>
    public static IReadOnlyDictionary<string, EditionDefaults> Known { get; } = new Dictionary<string, EditionDefaults>(StringComparer.Ordinal)
    {
        ["essential"] = new EditionDefaults("essential", new LicenceQuotas(DeviceUnits: 100, DesktopSeats: 2, WebSeats: 2, MobileUsers: 0, Nodes: 1, RemoteHosts: 0), []),
        ["professional"] = new EditionDefaults("professional", new LicenceQuotas(DeviceUnits: 500, DesktopSeats: 8, WebSeats: 5, MobileUsers: 10, Nodes: 2, RemoteHosts: 5), ["opt.scripting"]),
        ["enterprise"] = new EditionDefaults("enterprise", new LicenceQuotas(DeviceUnits: 5000, DesktopSeats: 50, WebSeats: 50, MobileUsers: 100, Nodes: 8, RemoteHosts: 50), ["opt.scripting", "opt.reports.scheduled"]),
    };

    /// <summary>Gets the defaults of an edition name, or <see langword="null"/> when unknown.</summary>
    /// <param name="edition">The edition name.</param>
    /// <returns>The defaults, or <see langword="null"/>.</returns>
    public static EditionDefaults? Find(string edition) => Known.GetValueOrDefault(edition);

    /// <summary>
    /// Resolves the effective quotas of a payload: every quota the payload sets explicitly is kept; every quota
    /// left <see langword="null"/> falls back to the edition's default (or stays <see langword="null"/> for an
    /// unknown edition or a quota the edition does not default).
    /// </summary>
    /// <param name="edition">The edition name.</param>
    /// <param name="payloadQuotas">The payload's explicit quotas.</param>
    /// <returns>The effective quotas.</returns>
    public static LicenceQuotas ResolveQuotas(string edition, LicenceQuotas payloadQuotas)
    {
        var defaults = Find(edition)?.Quotas ?? new LicenceQuotas();
        return new LicenceQuotas(
            payloadQuotas.DeviceUnits ?? defaults.DeviceUnits,
            payloadQuotas.DesktopSeats ?? defaults.DesktopSeats,
            payloadQuotas.WebSeats ?? defaults.WebSeats,
            payloadQuotas.MobileUsers ?? defaults.MobileUsers,
            payloadQuotas.Nodes ?? defaults.Nodes,
            payloadQuotas.RemoteHosts ?? defaults.RemoteHosts);
    }

    /// <summary>Resolves the effective feature/option keys: the union of the edition's included keys and the payload's.</summary>
    /// <param name="edition">The edition name.</param>
    /// <param name="payloadFeatures">The payload's explicit feature/option keys.</param>
    /// <returns>The effective feature/option keys, without duplicates.</returns>
    public static IReadOnlyList<string> ResolveFeatures(string edition, IReadOnlyList<string> payloadFeatures)
    {
        var defaults = Find(edition)?.IncludedFeatures ?? [];
        return [.. defaults.Union(payloadFeatures, StringComparer.Ordinal)];
    }
}
