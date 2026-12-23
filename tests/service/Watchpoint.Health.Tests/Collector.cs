using Watchpoint.Health.Contracts;

namespace Watchpoint.Health.Tests;

/// <summary>A collector returning what a function reads.</summary>
internal sealed class Collector(string name, string category, Func<IReadOnlyList<HealthReading>> read) : IHealthCollector
{
    public string Name => name;

    public string Category => category;

    public ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct) => ValueTask.FromResult(read());
}
