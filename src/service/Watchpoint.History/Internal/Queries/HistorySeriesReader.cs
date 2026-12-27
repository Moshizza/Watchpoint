using Watchpoint.Api.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.History.Internal.Policies;
using Watchpoint.History.Internal.Privacy;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Time;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.History.Internal.Queries;

/// <summary>One line of an answer; <see cref="Points"/> is <see langword="null"/> when there is nothing to be had for the caller.</summary>
internal sealed record SeriesLine(Guid Device, string Property, IReadOnlyList<SeriesPoint>? Points);

/// <summary>
/// The recorded numbers of several properties for one reader (spec HIS §7.1). The right is the one reports check: the device within
/// the reader's <c>operate.history.view</c>. A line says only "not found" for a device the reader may not see, a property the type
/// does not have, one that is not a number, is not recorded or may hold personal data, so that none of these can be told apart.
/// </summary>
internal sealed class HistorySeriesReader(
    IHistoryQueries history, IRegistryReader registry, ITypeCatalog types, PolicyResolver policies, PersonalFields personal, HistorySettings settings,
    TimeProvider time,
    IHistoryWindow? window = null)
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

        // One time limit for the whole request, however many queries it takes.
        using var deadline = new CancellationTokenSource(settings.TimeoutFor(user.ClientKind), time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            return await LinesAsync(user, items, from, to, bucket, both.Token).ConfigureAwait(false);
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
        List<(int Index, SeriesQuery Query)> wanted = new(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var (id, property) = items[i];
            lines[i] = new SeriesLine(id, property, null);
            if (Recorded(scope, DeviceId.From(id), property) is { } path)
            {
                wanted.Add((i, new SeriesQuery(DeviceId.From(id), path, from, to, bucket)));
            }
        }

        Error? failed = null;
        var options = new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = ct };
        await Parallel.ForEachAsync(wanted, options, async (one, stop) =>
        {
            var read = await history.QuerySeriesAsync(one.Query, stop).ConfigureAwait(false);
            if (read.TryGetValue(out var points, out var error))
            {
                // A bucket without a number is a gap: it has no point, never a zero.
                lines[one.Index] = lines[one.Index] with { Points = [.. points.Where(p => p is { Min: not null, Avg: not null, Max: not null, Count: > 0 })] };
            }
            else
            {
                failed = error;
            }
        }).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
        return failed is null ? lines : failed;
    }

    /// <summary>The path of a number that is recorded and that the reader may see; else <see langword="null"/>.</summary>
    private PropertyPath? Recorded(IVisibleScope scope, DeviceId id, string property) =>
        (scope.IsEverything || scope.Devices?.Contains(id) == true)
        && registry.GetDevice(id).TryGetValue(out var device, out _)
        && types.Get(device.Type).TryGetValue(out var type, out _)
        && type.Properties.Values.FirstOrDefault(p => p.Path.Value == property) is { ValueType: "integer" or "decimal" } definition
        && policies.Resolve(id, device.Type, property).Mode != HistoryMode.None
        && personal.OfProperty(property).Count == 0
            ? definition.Path
            : null;
}
