using System.Diagnostics.Metrics;

namespace Watchpoint.Automations.Internal.Engine;

/// <summary>The metrics of the automations (spec AUT §11).</summary>
internal sealed class AutomationMetrics : IDisposable
{
    private readonly Meter _meter;
    private readonly Counter<long> _runs;
    private readonly Histogram<double> _steps;

    /// <summary>Creates the instruments.</summary>
    /// <param name="store">The runs.</param>
    /// <param name="factory">The meter factory.</param>
    public AutomationMetrics(RunStore store, IMeterFactory? factory = null)
    {
        _meter = factory?.Create("Watchpoint.Automations") ?? new Meter("Watchpoint.Automations");
        _runs = _meter.CreateCounter<long>("watchpoint.automations.runs", description: "Runs that ended, and starts that did not run, by status");
        _steps = _meter.CreateHistogram<double>("watchpoint.automations.step.duration", "s", "How long the steps that send commands took");
        _meter.CreateObservableGauge("watchpoint.automations.running", () => store.Open().Count, description: "Runs that have not ended");
    }

    /// <summary>Runs ended.</summary>
    /// <param name="status">How.</param>
    /// <param name="count">How many.</param>
    public void Ended(string status, int count) => _runs.Add(count, new KeyValuePair<string, object?>("status", status));

    /// <summary>A step took some time.</summary>
    /// <param name="duration">How long.</param>
    public void StepTook(TimeSpan duration) => _steps.Record(duration.TotalSeconds);

    /// <inheritdoc />
    public void Dispose() => _meter.Dispose();
}
