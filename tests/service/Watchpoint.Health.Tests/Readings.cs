using Watchpoint.Health.Contracts;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Health.Tests;

/// <summary>Builders of readings and instants for the evaluator tests.</summary>
internal static class Readings
{
    public static readonly DateTimeOffset T0 = new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);

    public static DateTimeOffset At(double seconds) => T0.AddSeconds(seconds);

    public static HealthReading One(string item, string metric, decimal value, string category = HealthCategories.Node) =>
        new(item, category, new Message("health.items.test", new Dictionary<string, object?>()), [new MetricReading(metric, value, "%")]);

    public static HealthReading Reported(string item, HealthStatus state, string category = HealthCategories.Integrations) =>
        new(item, category, new Message("health.items.test", new Dictionary<string, object?>()), [], state);
}
