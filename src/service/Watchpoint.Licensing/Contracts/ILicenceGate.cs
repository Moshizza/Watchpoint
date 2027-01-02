namespace Watchpoint.Licensing.Contracts;

/// <summary>
/// The licensing module's public entry point for other modules (spec LIC §6): the cached current status, feature
/// entitlement checks, and quota checks. Gate implementations that enforce these checks (CFG publish validator,
/// IDN seat admission, IRT feature gate, HIS window policy) are added by T7.02.
/// </summary>
public interface ILicenceGate
{
    /// <summary>Gets the current, cached licensing status (updated by validation, spec LIC §7).</summary>
    LicenceStatus Status { get; }

    /// <summary>
    /// Returns whether a feature or option key is currently allowed: <c>included</c> package features are always
    /// allowed; <c>standard</c>/<c>advanced</c> package features and <c>opt.*</c> options require the key to be
    /// present in the active licence (spec LIC §6).
    /// </summary>
    /// <param name="feature">The feature or option key (<c>int.&lt;key&gt;</c> or <c>opt.&lt;key&gt;</c>).</param>
    /// <returns><see langword="true"/> when allowed.</returns>
    bool IsAllowed(string feature);

    /// <summary>
    /// Returns whether what was published with a feature or option goes on, also when it is started again. As
    /// <see cref="IsAllowed"/>, and also in the restricted mode when no licence says what the site has, as after the trial: it was
    /// allowed when it was published, and nothing new can be (spec LIC §10).
    /// </summary>
    /// <param name="feature">The feature or option key.</param>
    /// <returns><see langword="true"/> when it goes on.</returns>
    bool MayGoOn(string feature);

    /// <summary>Checks a projected quota value against the active licence's limit (spec LIC §6).</summary>
    /// <param name="quota">The quota to check.</param>
    /// <param name="projected">The usage value after the pending change.</param>
    /// <returns>The check result.</returns>
    QuotaCheck CheckQuota(QuotaName quota, decimal projected);

    /// <summary>
    /// Gets whether schedules of reports are paused: the site is restricted (spec LIC §10). False while the status is not
    /// yet known.
    /// </summary>
    bool ReportSchedulesPaused { get; }

    /// <summary>Raised whenever <see cref="Status"/> changes (published on the <c>system</c> topic as <c>licensing.statusChanged</c>).</summary>
    event Action<LicenceStatus>? Changed;
}
