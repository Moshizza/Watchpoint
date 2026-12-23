namespace Watchpoint.Health.Contracts;

/// <summary>Which side of a threshold is the bad side.</summary>
public enum ThresholdDirection
{
    /// <summary>Breached when the value is at or above the threshold (CPU, latency, lag).</summary>
    Above,

    /// <summary>Breached when the value is below the threshold (free disk, days before certificate expiry).</summary>
    Below,
}

/// <summary>
/// The thresholds of one metric (spec HLT §5): breached for <see cref="Sustain"/> raises the status, and the status only
/// recovers once the value has stayed on the safe side of 90 % of the threshold (110 % for <see cref="ThresholdDirection.Below"/>)
/// for two minutes.
/// </summary>
/// <param name="Metric">The metric key, e.g. <c>node.cpu</c>.</param>
/// <param name="Direction">The bad side.</param>
/// <param name="Warning">The warning threshold, or null for none.</param>
/// <param name="Error">The error threshold, or null for none.</param>
/// <param name="Sustain">How long the breach must last before the status changes; zero for immediate thresholds.</param>
public sealed record ThresholdRule(string Metric, ThresholdDirection Direction, decimal? Warning, decimal? Error, TimeSpan Sustain)
{
    /// <summary>The default sustain duration (spec HLT §5).</summary>
    public static readonly TimeSpan DefaultSustain = TimeSpan.FromMinutes(2);

    /// <summary>How long a value must stay in the recovery band before the status goes down.</summary>
    public static readonly TimeSpan RecoveryHold = TimeSpan.FromMinutes(2);

    /// <summary>The longest sustain duration a thresholds document may set.</summary>
    public static readonly TimeSpan MaxSustain = TimeSpan.FromHours(1);

    /// <summary>Whether <paramref name="value"/> breaches <paramref name="threshold"/>.</summary>
    /// <param name="value">The measured value.</param>
    /// <param name="threshold">The threshold, or null.</param>
    /// <returns>True when the threshold is set and breached.</returns>
    public bool Breaches(decimal value, decimal? threshold) => threshold is { } t && (Direction == ThresholdDirection.Above ? value >= t : value < t);

    /// <summary>Whether <paramref name="value"/> is outside the recovery band of <paramref name="threshold"/> (still too close to recover).</summary>
    /// <param name="value">The measured value.</param>
    /// <param name="threshold">The threshold, or null.</param>
    /// <returns>True when the threshold is set and the value has not moved 10 % away from it on the safe side.</returns>
    public bool HoldsAgainstRecovery(decimal value, decimal? threshold) => threshold is { } t
        && (Direction == ThresholdDirection.Above ? value >= t * 0.9m : value < t * 1.1m);
}

/// <summary>
/// The site's <c>system.healthThresholds</c> configuration document (spec HLT §5): rules that replace the defaults of
/// the metrics they name; the other metrics keep their defaults.
/// </summary>
/// <param name="Rules">The overriding rules, at most one per metric.</param>
public sealed record HealthThresholds(IReadOnlyList<ThresholdRule> Rules)
{
    /// <summary>The document key in the configuration.</summary>
    public const string DocumentKey = "system.healthThresholds";

    /// <summary>An empty document: every metric uses its default.</summary>
    public static HealthThresholds Empty { get; } = new([]);
}
