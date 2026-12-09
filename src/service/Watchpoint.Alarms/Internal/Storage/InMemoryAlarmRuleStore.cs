using System.Collections.Concurrent;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Internal.Storage;

/// <summary>An <see cref="IAlarmRuleStore"/> in memory: the default until the host registers the database store, and the store of unit tests.</summary>
internal sealed class InMemoryAlarmRuleStore : IAlarmRuleStore
{
    private readonly ConcurrentDictionary<AlarmRuleId, AlarmRule> _rules = new();
    private readonly ConcurrentDictionary<Guid, RuleOverride> _overrides = new();
    private readonly ConcurrentDictionary<string, string> _settings = new();

    public Task<IReadOnlyList<AlarmRule>> ListRulesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AlarmRule>>([.. _rules.Values]);

    public Task SaveRuleAsync(AlarmRule rule, CancellationToken ct)
    {
        _rules[rule.Id] = rule;
        return Task.CompletedTask;
    }

    public Task<bool> DeleteRuleAsync(AlarmRuleId id, CancellationToken ct)
    {
        foreach (var o in _overrides.Values.Where(o => o.Rule == id))
        {
            _overrides.TryRemove(o.Id, out _);
        }

        return Task.FromResult(_rules.TryRemove(id, out _));
    }

    public Task<IReadOnlyList<RuleOverride>> ListOverridesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<RuleOverride>>([.. _overrides.Values]);

    public Task SaveOverrideAsync(RuleOverride value, CancellationToken ct)
    {
        _overrides[value.Id] = value;
        return Task.CompletedTask;
    }

    public Task<bool> DeleteOverrideAsync(Guid id, CancellationToken ct) => Task.FromResult(_overrides.TryRemove(id, out _));

    public Task<string?> GetSettingAsync(string key, CancellationToken ct) => Task.FromResult(_settings.TryGetValue(key, out var v) ? v : null);

    public Task SetSettingAsync(string key, string json, CancellationToken ct)
    {
        _settings[key] = json;
        return Task.CompletedTask;
    }
}
