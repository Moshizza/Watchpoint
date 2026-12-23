using Watchpoint.Health.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Health.Internal.Thresholds;

/// <summary>The rules in force: the defaults, replaced metric by metric by the site's thresholds document (HLT-U-015).</summary>
internal sealed class ThresholdSet
{
    private readonly IReadOnlyDictionary<string, ThresholdRule> _rules;

    private ThresholdSet(IReadOnlyDictionary<string, ThresholdRule> rules) => _rules = rules;

    /// <summary>The defaults alone.</summary>
    public static ThresholdSet Defaults { get; } = new(DefaultThresholds.Rules);

    /// <summary>The defaults overridden by a (valid) document.</summary>
    /// <param name="document">The site's document.</param>
    /// <returns>The rules in force.</returns>
    public static ThresholdSet From(HealthThresholds document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var rules = new Dictionary<string, ThresholdRule>(DefaultThresholds.Rules, StringComparer.Ordinal);
        foreach (var rule in document.Rules)
        {
            rules[rule.Metric] = rule;
        }

        return new ThresholdSet(rules);
    }

    /// <summary>The rule of a metric, or null when the metric has no thresholds.</summary>
    /// <param name="metric">The metric key.</param>
    /// <returns>The rule.</returns>
    public ThresholdRule? Find(string metric) => _rules.GetValueOrDefault(metric);

    /// <summary>Validates a thresholds document (spec HLT §5, §10 <c>health.thresholds.invalid</c>).</summary>
    /// <param name="document">The document.</param>
    /// <returns>Success, or the field problems.</returns>
    public static Result Validate(HealthThresholds document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var problems = new List<FieldError>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < document.Rules.Count; i++)
        {
            var rule = document.Rules[i];
            var path = $"/rules/{i}";
            if (rule is null)
            {
                problems.Add(HealthErrors.Field(path, "required"));
                continue;
            }

            if (!DefaultThresholds.Rules.TryGetValue(rule.Metric ?? string.Empty, out var defaults))
            {
                problems.Add(HealthErrors.Field($"{path}/metric", "unknown_metric", ("metric", rule.Metric)));
                continue;
            }

            if (!seen.Add(rule.Metric!))
            {
                problems.Add(HealthErrors.Field($"{path}/metric", "duplicate_metric", ("metric", rule.Metric)));
            }

            if (rule.Direction != defaults.Direction)
            {
                problems.Add(HealthErrors.Field($"{path}/direction", "direction_fixed", ("expected", defaults.Direction.ToString().ToLowerInvariant())));
            }

            if (rule.Warning is null && rule.Error is null)
            {
                problems.Add(HealthErrors.Field(path, "no_threshold"));
            }

            if (rule.Warning is < 0 || rule.Error is < 0)
            {
                problems.Add(HealthErrors.Field(rule.Warning is < 0 ? $"{path}/warning" : $"{path}/error", "negative"));
            }

            // The error threshold is the worse one: above the warning for Above metrics, below it for Below metrics.
            if (rule is { Warning: { } w, Error: { } e } && (defaults.Direction == ThresholdDirection.Above ? e <= w : e >= w))
            {
                problems.Add(HealthErrors.Field($"{path}/error", "order", ("warning", w), ("error", e)));
            }

            if (rule.Sustain < TimeSpan.Zero || rule.Sustain > ThresholdRule.MaxSustain)
            {
                problems.Add(HealthErrors.Field($"{path}/sustain", "sustain_range", ("max", "PT1H")));
            }
        }

        return problems.Count == 0 ? Result.Success() : HealthErrors.ThresholdsInvalid(problems);
    }
}
