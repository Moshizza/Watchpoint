using Watchpoint.Licensing.Contracts;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>
/// <see cref="ILicenceGate"/> implementation: a thin wrapper over the validator's cached status and resolved
/// quotas/features (spec LIC §6).
/// </summary>
/// <param name="validator">The validator.</param>
/// <param name="time">Time provider, for the status returned before the first validation run.</param>
internal sealed class LicenceGate(LicenceValidator validator, TimeProvider time) : ILicenceGate, IDisposable
{
    private bool _subscribed;

    /// <inheritdoc />
    public LicenceStatus Status => validator.Cached ?? validator.LastKnown ?? BootstrapStatus();

    /// <inheritdoc />
    public event Action<LicenceStatus>? Changed
    {
        add
        {
            if (!_subscribed)
            {
                validator.StatusChanged += OnStatusChanged;
                _subscribed = true;
            }

            _changed += value;
        }
        remove => _changed -= value;
    }

    private event Action<LicenceStatus>? _changed;

    /// <inheritdoc />
    public bool IsAllowed(string feature)
    {
        ArgumentNullException.ThrowIfNull(feature);
        // Without known limits nothing is refused, unless there is no licence at all or its grace is over.
        return (validator.CachedQuotas is null && !Closed) || validator.CachedFeatures.Contains(feature);
    }

    /// <inheritdoc />
    public bool MayGoOn(string feature)
    {
        ArgumentNullException.ThrowIfNull(feature);
        return validator.CachedQuotas is null || validator.CachedFeatures.Contains(feature);
    }

    /// <inheritdoc />
    public QuotaCheck CheckQuota(QuotaName quota, decimal projected)
    {
        var used = QuotaUsed(quota);
        var limit = QuotaLimit(quota);
        return new QuotaCheck(quota, used, projected, limit, limit is null || projected <= limit);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_subscribed)
        {
            validator.StatusChanged -= OnStatusChanged;
            _subscribed = false;
        }
    }

    private void OnStatusChanged(LicenceStatus status) => _changed?.Invoke(status);

    private LicenceStatus BootstrapStatus()
    {
        var now = time.GetUtcNow();
        return new LicenceStatus(LicenceState.Unknown, [], null, Usage.Empty(now), now);
    }

    /// <inheritdoc />
    public bool ReportSchedulesPaused => validator.Cached?.State is LicenceState.Restricted or LicenceState.Unlicensed;

    private bool Closed => Status.State is LicenceState.Unlicensed or LicenceState.Restricted;

    private decimal QuotaUsed(QuotaName quota)
    {
        var usage = Status.Usage;
        return quota switch
        {
            QuotaName.DeviceUnits => usage.DeviceUnits,
            QuotaName.DesktopSeats => usage.DesktopSeats,
            QuotaName.WebSeats => usage.WebSeats,
            QuotaName.MobileUsers => usage.MobileUsers,
            QuotaName.Nodes => usage.Nodes,
            QuotaName.RemoteHosts => usage.RemoteHosts ?? 0,
            _ => throw new ArgumentOutOfRangeException(nameof(quota), quota, "Unknown quota."),
        };
    }

    private decimal? QuotaLimit(QuotaName quota)
    {
        var quotas = validator.CachedQuotas;
        if (quotas is null)
        {
            // Without a licence nothing may grow; while the state is unknown or in grace nothing is refused.
            return Closed ? 0m : null;
        }

        return quota switch
        {
            QuotaName.DeviceUnits => quotas.DeviceUnits,
            QuotaName.DesktopSeats => quotas.DesktopSeats,
            QuotaName.WebSeats => quotas.WebSeats,
            QuotaName.MobileUsers => quotas.MobileUsers,
            QuotaName.Nodes => quotas.Nodes,
            QuotaName.RemoteHosts => quotas.RemoteHosts,
            _ => throw new ArgumentOutOfRangeException(nameof(quota), quota, "Unknown quota."),
        };
    }
}
