using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Internal.Rules;

/// <summary>A rule as it applies to one device once the overrides are resolved (spec ALM §4.3).</summary>
/// <param name="Enabled">Whether the rule is enabled for the device.</param>
/// <param name="Priority">The priority.</param>
/// <param name="StartDelay">The start delay.</param>
/// <param name="EndDelay">The end delay.</param>
/// <param name="Procedure">The procedure.</param>
public sealed record EffectiveRule(bool Enabled, int Priority, TimeSpan StartDelay, TimeSpan EndDelay, ProcedureId? Procedure);

/// <summary>
/// Resolves the overrides of a rule for a device: the most specific override wins — device over tag over location, a deeper location over
/// a shallower one — field by field (a field an override leaves unset comes from the next one, then from the rule). Results are cached per
/// (rule, device) until the rules, the overrides or the registry change.
/// </summary>
/// <param name="facts">The registry.</param>
public sealed class OverrideResolver(IDeviceFactsSource facts)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<(AlarmRuleId, DeviceId), EffectiveRule> _cache = [];
    private IReadOnlyList<RuleOverride> _overrides = [];
    private long _revision = long.MinValue;

    /// <summary>Replaces the overrides; the cache is dropped.</summary>
    /// <param name="overrides">The overrides.</param>
    public void SetOverrides(IReadOnlyList<RuleOverride> overrides)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        lock (_lock)
        {
            _overrides = overrides;
            _cache.Clear();
        }
    }

    /// <summary>Drops the cache (the rules changed).</summary>
    public void Invalidate()
    {
        lock (_lock)
        {
            _cache.Clear();
        }
    }

    /// <summary>Gets a rule as it applies to a device.</summary>
    /// <param name="rule">The rule.</param>
    /// <param name="device">The device.</param>
    /// <returns>The effective rule.</returns>
    public EffectiveRule Resolve(AlarmRule rule, DeviceId device)
    {
        ArgumentNullException.ThrowIfNull(rule);
        lock (_lock)
        {
            if (facts.Revision != _revision)
            {
                _cache.Clear();
                _revision = facts.Revision;
            }

            if (_cache.TryGetValue((rule.Id, device), out var cached) && cached is not null)
            {
                return cached;
            }

            var effective = Compute(rule, facts.Find(device));
            _cache[(rule.Id, device)] = effective;
            return effective;
        }
    }

    private EffectiveRule Compute(AlarmRule rule, DeviceFacts? device)
    {
        var enabled = rule.Enabled;
        var priority = rule.Priority;
        var start = rule.StartDelay;
        var end = rule.EndDelay;
        var procedure = rule.Procedure;
        if (device is not null)
        {
            foreach (var o in _overrides.Where(o => o.Rule == rule.Id && Applies(o.AppliesTo, device) is not null)
                .OrderByDescending(o => Applies(o.AppliesTo, device)!.Value).ThenByDescending(o => o.Version))
            {
                // Walking from the most specific: the first override that sets a field settles it; the rest only fill gaps.
                enabled = o.Enabled ?? enabled;
                priority = o.Priority ?? priority;
                start = o.StartDelay ?? start;
                end = o.EndDelay ?? end;
                procedure = o.Procedure ?? procedure;
            }
        }

        return new EffectiveRule(enabled, priority, start, end, procedure);
    }

    /// <summary>The specificity of an override for a device, or <see langword="null"/> when it does not apply: device 3000, tag 2000, location 1000 + depth.</summary>
    private static int? Applies(RuleScope scope, DeviceFacts device)
    {
        if (scope.Devices is { } devices)
        {
            return devices.Contains(device.Id) ? 3000 : null;
        }

        if (scope.TagsAll is not null || scope.TagsAny is not null)
        {
            return ScopeResolver.Check(new RuleScope(TagsAll: scope.TagsAll, TagsAny: scope.TagsAny, TagsExclude: scope.TagsExclude), device) ? 2000 : null;
        }

        if (scope.LocationsSubtree is { } locations)
        {
            // Locations are listed deepest first: the deeper the matching location, the longer the chain behind it.
            for (var i = 0; i < device.Locations.Count; i++)
            {
                if (locations.Contains(device.Locations[i]))
                {
                    return 1000 + (device.Locations.Count - i);
                }
            }
        }

        return null;
    }
}
