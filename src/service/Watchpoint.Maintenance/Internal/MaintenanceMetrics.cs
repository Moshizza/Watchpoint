using System.Diagnostics.Metrics;
using Watchpoint.Maintenance.Contracts;

namespace Watchpoint.Maintenance.Internal;

/// <summary>Metrics of the maintenance module (spec MNT §10): meter <c>Watchpoint.Maintenance</c>.</summary>
internal sealed class MaintenanceMetrics : IDisposable
{
    public const string MeterName = "Watchpoint.Maintenance";

    private readonly Meter _meter;
    private readonly IMaintenanceStatus _status;

    public MaintenanceMetrics(IMaintenanceStatus status, IMeterFactory? meterFactory = null)
    {
        _status = status ?? throw new ArgumentNullException(nameof(status));
        _meter = meterFactory?.Create(MeterName) ?? new Meter(MeterName);
        _meter.CreateObservableGauge("watchpoint.maintenance.active", Observe, description: "Active maintenance periods, by scope.");
    }

    public void Dispose() => _meter.Dispose();

    private IEnumerable<Measurement<int>> Observe()
    {
        var active = _status.Active;
        yield return new Measurement<int>(active.Count(p => p.Scope.WholeSite), new KeyValuePair<string, object?>("scope", "site"));
        yield return new Measurement<int>(active.Count(p => !p.Scope.WholeSite), new KeyValuePair<string, object?>("scope", "location"));
    }
}
