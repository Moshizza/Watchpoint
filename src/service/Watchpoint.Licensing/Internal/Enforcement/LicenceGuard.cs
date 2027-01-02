using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Watchpoint.Identity.Contracts;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Validation;

namespace Watchpoint.Licensing.Internal.Enforcement;

/// <summary>
/// What every gate asks (spec LIC §10). Before the first evaluation, and while the last one failed (the database is away), what was last known goes
/// on: its limits for what is new, and a restriction. A node that never knew anything refuses nothing. The limits are read from the signed licence itself and held
/// against those of the evaluation.
/// </summary>
internal sealed class LicenceGuard(LicenceValidator validator, TrustedKeys? keys = null, ILogger<LicenceGuard>? logger = null)
{
    private LicenceLimits? _told;

    /// <summary>Gets the status last known, or <see langword="null"/> when there is none.</summary>
    public LicenceStatus? Known => validator.Cached ?? validator.LastKnown;

    /// <summary>Gets whether the site is restricted: nothing grows until a valid licence is imported.</summary>
    public bool Closed => Known?.State is LicenceState.Restricted or LicenceState.Unlicensed;

    /// <summary>Gets the seat limit of a client kind, or <see langword="null"/> when there is none or it is not known.</summary>
    public int? SeatLimit(ClientKind kind) => Known is null ? null : kind switch
    {
        ClientKind.Desktop => Limits().Quotas?.DesktopSeats,
        ClientKind.Web => Limits().Quotas?.WebSeats,
        _ => null,
    };

    /// <summary>Gets the limit of mobile users, or <see langword="null"/> when there is none or it is not known.</summary>
    public int? MobileUserLimit => Known is null ? null : Limits().Quotas?.MobileUsers;

    /// <summary>Gets the limit of remote hosts, or <see langword="null"/> when there is none or it is not known.</summary>
    public int? RemoteHostLimit => Known is null ? null : Limits().Quotas?.RemoteHosts;

    /// <summary>Gets the device unit limit, or <see langword="null"/> when there is none or it is not known. That of the trial holds after its end.</summary>
    public decimal? DeviceUnitLimit => Known is null ? null : Limits().Quotas?.DeviceUnits ?? (Known.State == LicenceState.Unlicensed ? TrialService.DeviceUnits : null);

    /// <summary>Gets whether the licence includes a feature; unknown limits refuse nothing.</summary>
    public bool Includes(string feature) => Known is null || Limits() is not { Quotas: not null } limits || limits.Features.Contains(feature);

    /// <summary>Gets whether the site runs on the trial.</summary>
    public bool InTrial => Known is { State: LicenceState.Trial or LicenceState.Grace, Licence.ModelKind: Format.LicenceModelKind.Trial };

    // What the licence says counts; the evaluation must have come to the same.
    private LicenceLimits Limits()
    {
        var evaluated = validator.Limits;
        if (evaluated.ReadAgain(keys ?? TrustedKeys.Embedded) is not { } read)
        {
            return evaluated;
        }

        if ((read.Quotas != evaluated.Quotas || !read.Features.SetEquals(evaluated.Features)) && !ReferenceEquals(_told, evaluated))
        {
            _told = evaluated;
            LicensingLog.LimitsDiffer(logger ?? NullLogger<LicenceGuard>.Instance, Text(evaluated), Text(read));
        }

        return read;

        static string Text(LicenceLimits limits) => $"{limits.Quotas}, {string.Join(' ', limits.Features.Order(StringComparer.Ordinal))}";
    }
}
