namespace Watchpoint.Alarms.Contracts;

/// <summary>Persistence of alarm rules, rule overrides and alarm settings (spec ALM §3, schema <c>wp_alarms</c>).</summary>
public interface IAlarmRuleStore
{
    /// <summary>Lists every rule.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The rules.</returns>
    Task<IReadOnlyList<AlarmRule>> ListRulesAsync(CancellationToken ct);

    /// <summary>Inserts or replaces a rule.</summary>
    /// <param name="rule">The rule.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task SaveRuleAsync(AlarmRule rule, CancellationToken ct);

    /// <summary>Deletes a rule and its overrides.</summary>
    /// <param name="id">The rule.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><see langword="true"/> when it existed.</returns>
    Task<bool> DeleteRuleAsync(Watchpoint.Kernel.Ids.AlarmRuleId id, CancellationToken ct);

    /// <summary>Lists every override.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The overrides.</returns>
    Task<IReadOnlyList<RuleOverride>> ListOverridesAsync(CancellationToken ct);

    /// <summary>Inserts or replaces an override.</summary>
    /// <param name="value">The override.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task SaveOverrideAsync(RuleOverride value, CancellationToken ct);

    /// <summary>Deletes an override.</summary>
    /// <param name="id">The override.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><see langword="true"/> when it existed.</returns>
    Task<bool> DeleteOverrideAsync(Guid id, CancellationToken ct);

    /// <summary>Gets a setting document (<c>priorityBands</c>…).</summary>
    /// <param name="key">The key.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The JSON text, or <see langword="null"/>.</returns>
    Task<string?> GetSettingAsync(string key, CancellationToken ct);

    /// <summary>Sets a setting document.</summary>
    /// <param name="key">The key.</param>
    /// <param name="json">The JSON text.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task SetSettingAsync(string key, string json, CancellationToken ct);
}
