using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Watchpoint.Automations.Internal.Engine;

/// <summary>Settings of the automations (section <c>Automations</c>, spec AUT §11): the limits for the whole site, and how long runs are kept.</summary>
/// <param name="MaxRunning">The most runs at once.</param>
/// <param name="MaxStartsPerMinute">The most starts within a minute.</param>
/// <param name="MaxAlarmsPerMinute">The most alarms one automation raises within a minute; more are counted in the last one.</param>
/// <param name="HistoryDays">How many days the lists have a run after its end.</param>
internal sealed record AutomationsOptions(int MaxRunning = 200, int MaxStartsPerMinute = 600, int MaxAlarmsPerMinute = 20, int HistoryDays = 90)
{
    /// <summary>Reads the section.</summary>
    /// <param name="configuration">The configuration.</param>
    /// <returns>The settings.</returns>
    /// <exception cref="InvalidOperationException">A setting is invalid.</exception>
    public static AutomationsOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection("Automations");
        var defaults = new AutomationsOptions();
        return new(Number(nameof(MaxRunning), defaults.MaxRunning, 5_000), Number(nameof(MaxStartsPerMinute), defaults.MaxStartsPerMinute, 10_000),
            Number(nameof(MaxAlarmsPerMinute), defaults.MaxAlarmsPerMinute, 1_000), Number(nameof(HistoryDays), defaults.HistoryDays, 3_650));

        int Number(string key, int fallback, int max) => section[key] is not { } text ? fallback
            : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= 1 && value <= max ? value
            : throw new InvalidOperationException($"Invalid automations settings: Automations:{key} must be a number from 1 to {max}.");
    }
}
