using System.Text.Json;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Time;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Model;

namespace Watchpoint.Reports.Internal.Providers;

/// <summary>
/// <c>property.series</c>: the values of one numeric property of up to eight devices, per period. A device whose history the reader may not
/// see is left out and the report says that some are missing, without a name. A period without a value has no row: it is a gap, never 0.
/// </summary>
internal sealed class PropertySeriesSource(IHistoryQueries history, IRegistryReader registry, ITypeCatalog types, IHistoryWindow? window = null) : IReportDataSource
{
    public const string Permission = "operate.history.view";
    public const string DevicesName = "devices";
    public const string PropertyName = "property";

    /// <summary>The most rows; more are cut and the report says so.</summary>
    public const int MaxRows = AlarmStatsQuery.MaxRows;

    /// <summary>The note that devices are left out.</summary>
    public const string Hidden = "reports.notes.hiddenDevices";

    /// <summary>The note on what the mean is.</summary>
    public const string RecordedMean = "reports.notes.recordedMean";

    /// <summary>The numbers per hour of the last hours may not be there yet (HIS §10): these are read from the values themselves, for which any shorter width does.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromHours(3);

    private static readonly TimeSpan _hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan _half = TimeSpan.FromMinutes(30);

    public DataSourceDescriptor Descriptor { get; } = new("property.series", [Permission],
        [
            SourceArguments.Range, new(DevicesName, ParameterKind.Devices, Required: true), new(PropertyName, ParameterKind.Property, Required: true),
            SourceArguments.Period with { Required = true },
        ],
        [
            new("period", DataType.Date), new("source", DataType.Text), new("property", DataType.Term), new("mean", DataType.Number), new("smallest", DataType.Number),
            new("largest", DataType.Number), new("unit", DataType.Text),
        ], Aggregated: true);

    public async Task<Result<DataSet>> ReadAsync(IReadOnlyDictionary<string, JsonElement> arguments, ReportContext context, CancellationToken ct)
    {
        var (from, to) = SourceArguments.TimesOf(arguments, context);
        if (window.Refuse(from) is { } refused)
        {
            return refused;
        }

        var path = PropertyPath.FromTrusted(SourceArguments.TextOf(arguments, PropertyName)!);
        var wanted = ParameterValues.Ids(arguments[DevicesName])!.Select(DeviceId.From).Distinct().ToList();
        var scope = await context.Reader.GetVisibleScopeAsync(PermissionCode.FromTrusted(Permission), ct).ConfigureAwait(false);
        var devices = wanted.Where(id => LocationNames.Sees(scope, id)).Select(id => registry.GetDevice(id).TryGetValue(out var device, out _) ? device : null).OfType<Device>().ToList();
        var name = SourceArguments.Distinct(devices.Select(d => ((Guid?)d.Id.Value, (string?)LocationNames.NameOf(d, context.Culture))));
        var periods = SourceArguments.PeriodsOf(SourceArguments.TextOf(arguments, SourceArguments.PeriodName), from, to, context.TimeZone)!;

        // History keeps numbers per hour for longer than each value. The hour in which the range starts counts in whole.
        var (start, fresh) = (HourOf(from), HourOf(context.Now - Fresh));
        (DateTimeOffset From, DateTimeOffset To, TimeSpan Width)[] parts = [(start, to < fresh ? to : fresh, _hour), (start > fresh ? start : fresh, to, _half)];
        List<(DateTimeOffset Period, int Device, object?[] Row)> rows = [];
        for (var i = 0; i < devices.Count; i++)
        {
            var device = devices[i];
            List<SeriesPoint> points = [];
            foreach (var part in parts.Where(p => p.From < p.To))
            {
                if (!(await history.QuerySeriesAsync(new SeriesQuery(device.Id, path, part.From, part.To, part.Width), ct).ConfigureAwait(false)).TryGetValue(out var read, out var error))
                {
                    return error;
                }

                points.AddRange(read);
            }

            var unit = types.Get(device.Type).TryGetValue(out var type, out _) && type.Properties.TryGetValue(path, out var property) ? property.Unit : null;
            rows.AddRange(points.Where(h => h is { Avg: not null, Count: > 0 }).GroupBy(h => PeriodOf(periods, h.Time)).Select(g => (g.Key, i, new object?[]
            {
                g.Key, name(device.Id.Value, LocationNames.NameOf(device, context.Culture)), $"capabilities.{path.Capability}.properties.{path.Member}.name",
                (double)(g.Sum(h => h.Avg!.Value * h.Count) / g.Sum(h => (decimal)h.Count)), (double?)g.Min(h => h.Min), (double?)g.Max(h => h.Max), unit,
            })));
        }

        return new DataSet(Descriptor.Columns, [.. rows.OrderBy(r => r.Period).ThenBy(r => r.Device).Take(MaxRows).Select(r => r.Row)], rows.Count > MaxRows, periods,
            BlockNotes: devices.Count < wanted.Count ? [new(Hidden), new(RecordedMean, "mean")] : [new(RecordedMean, "mean")]);
    }

    private static DateTimeOffset HourOf(DateTimeOffset time) => new(time.UtcTicks - (time.UtcTicks % _hour.Ticks), TimeSpan.Zero);

    /// <summary>The period an hour belongs to: the last one that began when the hour did. In a zone with half hours it is the one the hour starts in.</summary>
    private static DateTimeOffset PeriodOf(IReadOnlyList<DateTimeOffset> periods, DateTimeOffset hour)
    {
        var (low, high) = (0, periods.Count - 1);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            (low, high) = periods[middle] <= hour ? (middle, high) : (low, middle - 1);
        }

        return periods[low];
    }
}
