using System.Text.Json;
using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Reports.Contracts;

namespace Watchpoint.Reports.Internal.Providers;

/// <summary>
/// <c>devices.availability</c>: how long devices and servers were offline, from their <c>health.*</c> events. What was never offline and had no
/// fault is not listed. While a server is away its devices have no events of their own (EVT §5): the server is listed, not each device.
/// </summary>
internal sealed class AvailabilitySource(IEventReader events, LocationNames locations) : IReportDataSource
{
    /// <summary>The most events read.</summary>
    public const int MaxEvents = 50_000;

    /// <summary>How far back a device that was offline all the time is looked for.</summary>
    public static readonly TimeSpan LookBack = TimeSpan.FromDays(31);

    private const string Offline = "health.wentOffline";
    private const string Online = "health.cameOnline";
    private const string Fault = "health.faultRaised";

    public DataSourceDescriptor Descriptor { get; } = new("devices.availability", [EventPermissions.View], [SourceArguments.Range, SourceArguments.Locations],
        [
            new("source", DataType.Text), new("location", DataType.Text), new("outages", DataType.WholeNumber), new("offline", DataType.Duration), new("longest", DataType.Duration),
            new("availability", DataType.Percent), new("faults", DataType.WholeNumber),
        ], Aggregated: true);

    public async Task<Result<DataSet>> ReadAsync(IReadOnlyDictionary<string, JsonElement> arguments, ReportContext context, CancellationToken ct)
    {
        var (from, to) = SourceArguments.TimesOf(arguments, context);

        // Nothing is known of the time to come: a range that ends later ends now.
        to = to > context.Now ? context.Now : to;
        if (from >= to)
        {
            return new DataSet(Descriptor.Columns, []);
        }

        var query = new EventQuery(from, to, Kinds: [Offline, Online, Fault], LocationsSubtree: SourceArguments.LocationsOf(arguments));
        if (!(await EventPages.ReadAsync(events, context.Reader, query, MaxEvents, ct).ConfigureAwait(false)).TryGetValue(out var within, out var error)
            || !(await EventPages.ReadAsync(events, context.Reader, query with { From = from - LookBack, To = from, Kinds = [Offline, Online] }, MaxEvents, ct).ConfigureAwait(false))
                .TryGetValue(out var before, out error))
        {
            return error;
        }

        var offlineAtStart = before.Events.Where(e => e.Source is not null).GroupBy(e => e.Source!.EntityId).Where(g => g.First().Kind == Offline).ToDictionary(g => g.Key, g => g.First());
        var name = SourceArguments.Distinct(within.Events.Concat(offlineAtStart.Values).Where(e => e.Source is not null).Select(e => ((Guid?)e.Source!.EntityId, e.Source.DisplayName)));
        var rows = within.Events.Where(e => e.Source is not null).GroupBy(e => e.Source!.EntityId).Select(g => (g.Key, Source: g.First().Source!, Events: g.Reverse().ToList()))
            .Concat(offlineAtStart.Where(o => within.Events.All(e => e.Source?.EntityId != o.Key)).Select(o => (o.Key, Source: o.Value.Source!, Events: new List<JournalEvent>())))
            .Select(entity =>
            {
                var outages = Outages([.. entity.Events.Where(e => e.Kind != Fault).Select(e => (e.ReceivedTime, e.Kind == Offline))], offlineAtStart.ContainsKey(entity.Key), from, to);
                var offline = outages.Sum(o => (o.To - o.From).TotalSeconds);
                return new object?[]
                {
                    name(entity.Key, entity.Source.DisplayName), locations.NameOf(entity.Source.LocationId?.Value, context.Culture), (long)outages.Count, offline,
                    outages.Count == 0 ? null : outages.Max(o => (o.To - o.From).TotalSeconds), 1 - (offline / (to - from).TotalSeconds), (long)entity.Events.Count(e => e.Kind == Fault),
                };
            })
            .OrderByDescending(r => (double)r[3]!).ThenByDescending(r => (long)r[6]!).ThenBy(r => r[0] as string, StringComparer.Ordinal);
        return new DataSet(Descriptor.Columns, [.. rows], within.More || before.More);
    }

    /// <summary>The times offline within a range.</summary>
    /// <param name="changes">The changes in the range, oldest first: the time, and whether it went offline.</param>
    /// <param name="offlineAtStart">Whether it was offline before the first one.</param>
    /// <param name="from">The start of the range.</param>
    /// <param name="to">Its end.</param>
    /// <returns>The outages, cut at the range.</returns>
    internal static IReadOnlyList<(DateTimeOffset From, DateTimeOffset To)> Outages(IReadOnlyList<(DateTimeOffset Time, bool Offline)> changes, bool offlineAtStart, DateTimeOffset from, DateTimeOffset to)
    {
        List<(DateTimeOffset, DateTimeOffset)> outages = [];

        // Coming back without having left means that it was away before: longer than is looked back.
        DateTimeOffset? since = offlineAtStart || changes is [{ Offline: false }, ..] ? from : null;
        foreach (var (time, offline) in changes)
        {
            if (offline)
            {
                since ??= time;
            }
            else if (since is { } start)
            {
                outages.Add((start, time));
                since = null;
            }
        }

        if (since is { } open)
        {
            outages.Add((open, to));
        }

        return outages;
    }
}
