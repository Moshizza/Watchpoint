using Watchpoint.Api.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.History.Internal.Policies;
using Watchpoint.History.Internal.Privacy;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Time;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Queries;

/// <summary>One line of an answer; <see cref="Points"/> is <see langword="null"/> when there is nothing to be had for the caller.</summary>
internal sealed record SeriesLine(Guid Device, string Property, IReadOnlyList<SeriesBucket>? Points);

/// <summary>
/// The recorded numbers of several properties for one reader (spec HIS §7.1). The right is the one reports check: the device within
/// the reader's <c>operate.history.view</c>. A line says only "not found" for a device the reader may not see, a property the type
/// does not have, one that is not a number, is not recorded or may hold personal data, so that none of these can be told apart.
/// </summary>
internal sealed class HistorySeriesReader(
    IHistoryQueries history, IKnownValues known, IRegistryReader registry, ITypeCatalog types, PolicyResolver policies, PersonalFields personal, HistorySettings settings,
    TimeProvider time,
    IHistoryWindow? window = null) : IPropertyHistory
{
    public const string Permission = "operate.history.view";

    /// <summary>The most properties of one request.</summary>
    public const int MaxItems = 100;

    /// <summary>The most buckets of one line.</summary>
    public const int MaxPoints = 1_000;

    /// <summary>A longer range than <see cref="LongRange"/> is read for at most this many items.</summary>
    public const int MaxItemsOfLongRange = 10;

    /// <summary>The longest range that <see cref="MaxItems"/> items may ask for.</summary>
    public static readonly TimeSpan LongRange = TimeSpan.FromDays(2);

    private const int Parallelism = 4;

    public async Task<Result<IReadOnlyList<SeriesLine>>> ReadAsync(ICurrentUser user, IReadOnlyList<(Guid Device, string Property)> items,
        DateTimeOffset from, DateTimeOffset to, int bucketSeconds, CancellationToken ct)
    {
        if (items.Count is 0 or > MaxItems)
        {
            return HistoryErrors.InvalidQuery("items", "count");
        }

        if (HistoryRange.Check(from, to, time.GetUtcNow(), devices: true) is { } range)
        {
            return range;
        }

        if (bucketSeconds < 1)
        {
            return HistoryErrors.InvalidQuery("bucket", "too_small");
        }

        if (items.Count > MaxItemsOfLongRange && to - from > LongRange)
        {
            return HistoryErrors.RangeTooLarge((int)LongRange.TotalDays);
        }

        var bucket = TimeSpan.FromSeconds(bucketSeconds);
        if ((to - from) / bucket > MaxPoints)
        {
            return HistoryErrors.TooManyPoints(MaxPoints);
        }

        if (window.Refuse(from) is { } restricted)
        {
            return restricted;
        }

        return await WithinTimeAsync(user, stop => LinesAsync(user, items, from, to, bucket, stop), ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    async Task<Result<IReadOnlyList<SeriesPoint>>> IPropertyHistory.ReadAsync(ICurrentUser reader, SeriesQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(query);
        if (query.Bucket is { } bucket)
        {
            return (await ReadAsync(reader, [(query.Device.Value, query.Path.Value)], query.From, query.To, (int)bucket.TotalSeconds, ct).ConfigureAwait(false)).TryGetValue(out var lines, out var error)
                ? lines[0].Points is { } points ? points.Select(p => new SeriesPoint(p.Time, null, p.Min, p.Avg, p.Max, p.Count)).ToList() : HistoryErrors.SeriesNotFound()
                : error;
        }

        if (HistoryRange.Check(query.From, query.To, time.GetUtcNow(), devices: true) is { } range)
        {
            return range;
        }

        return window.Refuse(query.From) is { } restricted ? restricted : await WithinTimeAsync(reader, stop => ChangesAsync(reader, query, stop), ct).ConfigureAwait(false);
    }

    private async Task<Result<IReadOnlyList<SeriesPoint>>> ChangesAsync(ICurrentUser reader, SeriesQuery query, CancellationToken ct)
    {
        await policies.RefreshAsync(ct).ConfigureAwait(false);
        var scope = await reader.GetVisibleScopeAsync(PermissionCode.FromTrusted(Permission), ct).ConfigureAwait(false);
        if (Recorded(scope, query.Device, query.Path.Value, numbers: false) is null)
        {
            return HistoryErrors.SeriesNotFound();
        }

        var read = await history.QuerySeriesAsync(query, ct).ConfigureAwait(false);
        return read.TryGetValue(out var points, out _) && points.Count > IPropertyHistory.MaxChanges ? HistoryErrors.TooManyPoints(IPropertyHistory.MaxChanges) : read;
    }

    /// <summary>One time limit for the whole request, however many queries it takes.</summary>
    private async Task<Result<T>> WithinTimeAsync<T>(ICurrentUser user, Func<CancellationToken, Task<Result<T>>> read, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(settings.TimeoutFor(user.ClientKind), time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            return await read(both.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return HistoryErrors.Timeout();
        }
    }

    private async Task<Result<IReadOnlyList<SeriesLine>>> LinesAsync(ICurrentUser user, IReadOnlyList<(Guid Device, string Property)> items,
        DateTimeOffset from, DateTimeOffset to, TimeSpan bucket, CancellationToken ct)
    {
        await policies.RefreshAsync(ct).ConfigureAwait(false);
        var scope = await user.GetVisibleScopeAsync(PermissionCode.FromTrusted(Permission), ct).ConfigureAwait(false);
        var lines = new SeriesLine[items.Count];
        List<Wanted> wanted = new(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var (id, property) = items[i];
            lines[i] = new SeriesLine(id, property, null);
            if (Recorded(scope, DeviceId.From(id), property) is var (device, definition))
            {
                wanted.Add(new Wanted(i, new SeriesQuery(DeviceId.From(id), definition.Path, from, to, bucket), Entities(device), definition.StaleAfter));
            }
        }

        if (wanted.Count == 0)
        {
            return lines;
        }

        // For all lines at once, before their buckets: a value stored in between is then in a bucket, never carried over by an older one.
        var request = new HistoryKnownRequest([.. wanted.Select(w => (w.Query.Device.Value, w.Query.Path.Value)).Distinct()], [.. wanted.SelectMany(w => w.Entities).Distinct()], from, to, bucket);
        if (!(await known.QueryKnownAsync(request, ct).ConfigureAwait(false)).TryGetValue(out var around, out var unread))
        {
            return unread;
        }

        var now = time.GetUtcNow();
        var until = Earliest(to, now, around.RecordedUntil + settings.RecordedTolerance ?? from);
        var gaps = around.Gaps.ToLookup(g => (g.EntityId, g.Path));
        var earlier = around.Earlier.Where(e => e.Value is not null).ToDictionary(e => (e.DeviceId, e.Path), e => (e.Value!.Value, e.Time));

        Error? failed = null;
        var options = new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = ct };
        await Parallel.ForEachAsync(wanted, options, async (one, stop) =>
        {
            var read = await history.QuerySeriesAsync(one.Query, stop).ConfigureAwait(false);
            if (read.TryGetValue(out var points, out var error))
            {
                var (device, path) = (one.Query.Device.Value, one.Query.Path.Value);
                var unknown = one.Entities.SelectMany(e => gaps[(e, HistoryGaps.Unreachable)].Concat(gaps[(e, HistoryGaps.Disabled)])).Concat(gaps[(device, path)]).Concat(gaps[(device, HistoryGaps.Moved)])
                    .Select(g => (g.Started, g.Ended ?? DateTimeOffset.MaxValue));
                var moved = gaps[(device, HistoryGaps.Moved)].Select(g => g.Ended).FirstOrDefault();
                lines[one.Index] = lines[one.Index] with
                {
                    Points = CarriedValues.Fill(points, earlier.TryGetValue((device, path), out var before) ? before : null, unknown, from, until, bucket, moved, one.Holds),
                };
            }
            else
            {
                failed = error;
            }
        }).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
        return failed is null ? lines : failed;
    }

    /// <summary>The device and the definition of a property the reader may have a series of; <see langword="null"/> for every other one.</summary>
    private (Device Device, PropertyDefinition Definition)? Recorded(IVisibleScope scope, DeviceId id, string property, bool numbers = true) =>
        (scope.IsEverything || scope.Devices?.Contains(id) == true)
        && registry.GetDevice(id).TryGetValue(out var device, out _)
        && types.Get(device.Type).TryGetValue(out var type, out _)
        && type.Properties.Values.FirstOrDefault(p => p.Path.Value == property) is { } definition
        && (!numbers || definition.ValueType is "integer" or "decimal")
        && policies.Resolve(id, device.Type, property).Mode != HistoryMode.None
        && personal.OfProperty(property).Count == 0
            ? (device, definition)
            : null;

    /// <summary>Whose gaps are those of the device: its own, those of its server and of the servers above, and those of everything.</summary>
    private List<Guid> Entities(Device device)
    {
        List<Guid> ids = [device.Id.Value, HistoryGaps.Everything];
        for (ServerId? id = device.ServerId; id is { } server && !ids.Contains(server.Value); id = registry.GetServer(server).TryGetValue(out var found, out _) ? found.ParentId : null)
        {
            ids.Add(server.Value);
        }

        return ids;
    }

    private static DateTimeOffset Earliest(params ReadOnlySpan<DateTimeOffset> times)
    {
        var first = times[0];
        foreach (var other in times)
        {
            first = other < first ? other : first;
        }

        return first;
    }

    /// <summary>A line that is read: its place in the answer, whose gaps count, and how long a value holds without news of it (<c>staleAfter</c>).</summary>
    private sealed record Wanted(int Index, SeriesQuery Query, IReadOnlyList<Guid> Entities, TimeSpan? Holds);
}
