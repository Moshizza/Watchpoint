using Watchpoint.Identity.Contracts;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Validation;

namespace Watchpoint.Licensing.Internal.Enforcement;

/// <summary>
/// What every gate asks (spec LIC §10). Before the first evaluation, and while the last one failed (the database is away), nothing is refused,
/// unless the site was restricted already or the state has been unknown for too long.
/// </summary>
internal sealed class LicenceGuard(LicenceValidator validator)
{
    /// <summary>Gets the evaluated status, or <see langword="null"/> when it is not known now.</summary>
    public LicenceStatus? Known => validator.Cached is var status && validator.LastRunFailed && !IsClosed(status) ? null : status;

    /// <summary>Gets whether the site is restricted: nothing grows until a valid licence is imported.</summary>
    public bool Closed => IsClosed(validator.Cached);

    private static bool IsClosed(LicenceStatus? status) => status?.State is LicenceState.Restricted or LicenceState.Unlicensed;

    /// <summary>Gets the seat limit of a client kind, or <see langword="null"/> when there is none or it is not known.</summary>
    public int? SeatLimit(ClientKind kind) => Known is null ? null : kind switch
    {
        ClientKind.Desktop => validator.CachedQuotas?.DesktopSeats,
        ClientKind.Web => validator.CachedQuotas?.WebSeats,
        _ => null,
    };

    /// <summary>Gets the device unit limit, or <see langword="null"/> when there is none or it is not known.</summary>
    public decimal? DeviceUnitLimit => Known is null ? null : validator.CachedQuotas?.DeviceUnits;

    /// <summary>Gets whether the licence includes a feature; unknown limits refuse nothing.</summary>
    public bool Includes(string feature) => Known is null || validator.CachedQuotas is null || validator.CachedFeatures.Contains(feature);

    /// <summary>Gets whether the site runs on the trial.</summary>
    public bool InTrial => Known is { State: LicenceState.Trial or LicenceState.Grace, Licence.ModelKind: Format.LicenceModelKind.Trial };
}
