using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Federation.Internal.Child;
using Watchpoint.Federation.Internal.Session;
using Watchpoint.Federation.Internal.Storage;
using Watchpoint.Federation.Protocol;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Federation.Internal.Central;

/// <summary>
/// Stores what comes from the children (spec FED §5). A batch and the place after it are one transaction, so after a cut or a failure nothing is missing and nothing is there twice. Only the
/// newest session of a link writes.
/// </summary>
internal sealed class ReceivedStore(IDbContextFactory<FederationDbContext> databases, TimeProvider time, ILogger<ReceivedStore> logger)
{
    /// <summary>So much of each kind is kept of one link: a site that has gone wild does not fill the database of this one.</summary>
    public const int MaxRows = 200_000;

    /// <summary>Where a child goes on, for each of its logs.</summary>
    public async Task<IReadOnlyList<Position>> PositionsAsync(FederationLinkId link, CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct).ConfigureAwait(false);
        return [.. (await db.Cursors.Where(c => c.LinkId == link.Value).ToListAsync(ct).ConfigureAwait(false)).Select(c => new Position { Log = c.Log, Incarnation = c.Incarnation, Position_ = (ulong)c.Position })];
    }

    /// <summary>Stores a batch.</summary>
    /// <returns>Where the session is then; <see langword="null"/> when another one has the link now.</returns>
    public async Task<Progress?> StoreAsync(LinkSession session, Progress progress, Batch batch, CancellationToken ct)
    {
        var (link, way) = (session.Entry.Link.Id.Value, batch.Upto.Log);
        await using var db = await databases.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        // Holds the row until the end: a newer session waits for this batch, or this one is refused.
        if (await db.LinkStates.Where(s => s.LinkId == link && s.Session == session.Number).ExecuteUpdateAsync(u => u.SetProperty(s => s.Session, s => s.Session), ct).ConfigureAwait(false) != 1)
        {
            return null;
        }

        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
        var past = false;
        if (Reading.IsLog(way))
        {
            var before = batch.Items.Any(i => i.Kind == ItemKinds.SetBegin) ? progress.Anew(batch) : progress;
            (progress, past) = before.Come(batch);
        }

        var run = new Run(db, link, way, past, session.Sites ?? new HashSet<Guid>());
        List<Item> rows = [];
        foreach (var item in batch.Items)
        {
            if (item.Kind is not (ItemKinds.SetBegin or ItemKinds.SetEnd or ItemKinds.Removed))
            {
                rows.Add(item);
                continue;
            }

            // These speak of many rows at once, so what came before must be there.
            await AddAsync(run, progress, rows, ct).ConfigureAwait(false);
            rows.Clear();
            if (item.Kind == ItemKinds.Removed)
            {
                if (Reading.Document<RemovedDocument>(item) is { Of: not null, Ids: not null } removed)
                {
                    await RemoveAsync(run, removed.Of, null, [.. removed.Ids], ct).ConfigureAwait(false);
                }
            }
            else if (Reading.Document<SetDocument>(item) is { Of: not null } set)
            {
                if (item.Kind == ItemKinds.SetBegin)
                {
                    progress = progress.Begin(way, set.Of);
                }
                else if (progress.End(way, set.Of) is (var next, { } number))
                {
                    progress = next;
                    await RemoveAsync(run, set.Of, number, [], ct).ConfigureAwait(false);
                }
            }
        }

        await AddAsync(run, progress, rows, ct).ConfigureAwait(false);
        if (Reading.IsLog(way))
        {
            await MoveAsync(run, batch, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return progress;
    }

    private async Task AddAsync(Run run, Progress progress, List<Item> items, CancellationToken ct)
    {
        Dictionary<(Type, Guid), ReceivedRow> rows = [];
        List<(ReceivedRow Row, Item Item)> come = [];
        foreach (var item in items)
        {
            if (Reading.SiteOf(item, run.Sites) is not { } site)
            {
                FederationLog.ItemNotRead(logger, item.Id.Length > 100 ? item.Id[..100] : item.Id, run.Link);
            }
            else if (item.Kind is ItemKinds.Health or ItemKinds.PersonalLimit)
            {
                await SiteAsync(run, progress, site, item, ct).ConfigureAwait(false);
            }
            else if (Reading.Row(item, run.Way) is { } row)
            {
                (row.LinkId, row.SiteId) = (run.Link, site);
                come.Add((row, item));
            }
            else if (item.Kind is ItemKinds.Alarm or ItemKinds.Event or ItemKinds.State or ItemKinds.Device or ItemKinds.Location)
            {
                FederationLog.ItemNotRead(logger, item.Id.Length > 100 ? item.Id[..100] : item.Id, run.Link);
            }
            else if (item.Kind is ItemKinds.Gap && Reading.Document<GapDocument>(item) is { } gap)
            {
                run.Lost += Math.Max(gap.Records, 0);
                run.HasGap = true;
            }
            else if (item.Kind is ItemKinds.Skipped && Reading.Document<SkippedDocument>(item) is { } skipped)
            {
                run.Skipped += Math.Max(skipped.Events, 0);
            }
        }

        foreach (var kind in come.Select(c => c.Row).GroupBy(r => r.GetType()))
        {
            Guid[] ids = [.. kind.Select(r => r.Id).Distinct()];
            foreach (var known in await KnownAsync(run, kind.Key, ids, ct).ConfigureAwait(false))
            {
                rows[(kind.Key, known.Id)] = known;
            }

            // Events are counted by nobody: they end with their retention, and come at the pace this site takes them.
            var room = kind.Key == typeof(ReceivedEvent) || ids.Length == rows.Keys.Count(k => k.Item1 == kind.Key) ? int.MaxValue : MaxRows - await CountAsync(run, kind.Key, ct).ConfigureAwait(false);
            foreach (var row in kind)
            {
                if (row is IInSet inSet)
                {
                    inSet.Set = progress.SetOf(run.Way, KindOf(kind.Key));
                }

                var known = rows.GetValueOrDefault((kind.Key, row.Id));
                if (known is null && room-- <= 0)
                {
                    FederationLog.TooManyRows(logger, MaxRows, KindOf(kind.Key), run.Link);
                    break;
                }

                if (Put(run.Past && !progress.Running.Contains((run.Way, ItemKinds.Alarm)), known, row))
                {
                    if (known is null)
                    {
                        run.Db.Add(row);
                        rows[(kind.Key, row.Id)] = row;
                    }
                    else
                    {
                        run.Db.Entry(known).CurrentValues.SetValues(row);
                    }
                }
            }
        }

        await run.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        run.Db.ChangeTracker.Clear();
    }

    /// <summary>Whether a row is written, and how an alarm of the past is.</summary>
    private static bool Put(bool past, ReceivedRow? known, ReceivedRow row)
    {
        switch (row)
        {
            case ReceivedEvent:
                // It never changes: the one that is there may have lost its personal data since.
                return known is null;

            case ReceivedAlarm alarm when past:
                // The set at the begin says what is open. What the log still tells of before is older than that, and nobody is called for an alarm that may be over.
                if (known is ReceivedAlarm { Open: true, Held: false } && alarm.Open)
                {
                    return false;
                }

                alarm.Held = alarm.Open;
                return true;

            default:
                return true;
        }
    }

    /// <summary>What is not there any more, or not for this site: what is not in a set, or what is named.</summary>
    private static async Task RemoveAsync(Run run, string of, long? set, Guid[] ids, CancellationToken ct)
    {
        var (db, link, way, isLog) = (run.Db, run.Link, run.Way, Reading.IsLog(run.Way));
        switch (of)
        {
            case ItemKinds.Alarm when isLog:
                // It stays as what was. Whether it is closed there this site does not know.
                await db.Alarms.Where(a => a.LinkId == link && a.Log == way && a.Open && (set == null ? ids.Contains(a.Id) : a.Set < set))
                    .ExecuteUpdateAsync(u => u.SetProperty(a => a.Open, false).SetProperty(a => a.Held, false).SetProperty(a => a.Left, true), ct).ConfigureAwait(false);
                break;
            case ItemKinds.State when !isLog:
                await db.States.Where(a => a.LinkId == link && (set == null ? ids.Contains(a.Id) : a.Set < set)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                break;
            case ItemKinds.Device when !isLog:
                await db.Devices.Where(a => a.LinkId == link && (set == null ? ids.Contains(a.Id) : a.Set < set)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                if (set is null)
                {
                    await db.States.Where(a => a.LinkId == link && ids.Contains(a.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                }

                break;
            case ItemKinds.Location when !isLog:
                await db.Locations.Where(a => a.LinkId == link && (set == null ? ids.Contains(a.Id) : a.Set < set)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                break;
            case ItemKinds.Health when !isLog && set is not null:
                await db.ChildSites.Where(a => a.LinkId == link && a.HealthSet < set).ExecuteUpdateAsync(u => u.SetProperty(a => a.Health, (string?)null), ct).ConfigureAwait(false);
                break;
            default:
                break;
        }
    }

    private static async Task SiteAsync(Run run, Progress progress, Guid site, Item item, CancellationToken ct)
    {
        var known = run.Db.ChildSites.Local.FirstOrDefault(s => s.SiteId == site) ?? await run.Db.ChildSites.SingleOrDefaultAsync(s => s.LinkId == run.Link && s.SiteId == site, ct).ConfigureAwait(false);
        if (known is null)
        {
            known = new ChildSiteRecord { LinkId = run.Link, SiteId = site };
            run.Db.Add(known);
        }

        if (item.Kind == ItemKinds.Health && Reading.Document<HealthDocument>(item) is { Overall: not null, Problems: not null })
        {
            (known.Health, known.HealthSet) = (item.Document.ToStringUtf8(), progress.SetOf(run.Way, ItemKinds.Health));
        }
        else if (item.Kind == ItemKinds.PersonalLimit && Reading.Document<PersonalLimitDocument>(item) is { } limit)
        {
            known.PersonalDays = limit.Days is { } days ? Math.Max(days, 0) : null;
        }
    }

    /// <summary>The place after the batch, in the same transaction.</summary>
    private async Task MoveAsync(Run run, Batch batch, CancellationToken ct)
    {
        if (!run.Past)
        {
            // It has caught up: what it has not said to be over is open now.
            await run.Db.Alarms.Where(a => a.LinkId == run.Link && a.Log == run.Way && a.Held).ExecuteUpdateAsync(u => u.SetProperty(a => a.Held, false), ct).ConfigureAwait(false);
        }

        var cursor = await run.Db.Cursors.SingleOrDefaultAsync(c => c.LinkId == run.Link && c.Log == run.Way, ct).ConfigureAwait(false);
        if (cursor is null)
        {
            cursor = new CursorRecord { LinkId = run.Link, Log = run.Way };
            run.Db.Add(cursor);
        }

        var place = (long)Math.Min(batch.Upto.Position_, long.MaxValue);
        (cursor.Incarnation, cursor.Position, cursor.Behind) = (batch.Upto.Incarnation, place, Math.Max((long)Math.Min(batch.End, long.MaxValue) - place, 0));
        cursor.At = batch.Items.Where(i => i.Kind is ItemKinds.Event or ItemKinds.Alarm).Select(Reading.At).LastOrDefault(a => a is not null) ?? cursor.At;
        cursor.Skipped += run.Skipped;
        if (run.HasGap)
        {
            (cursor.Lost, cursor.LostAt) = (cursor.Lost + run.Lost, time.GetUtcNow());
        }

        await run.Db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<ReceivedRow>> KnownAsync(Run run, Type type, Guid[] ids, CancellationToken ct)
    {
        return type.Name switch
        {
            nameof(ReceivedAlarm) => await Of(run.Db.Alarms).ConfigureAwait(false),
            nameof(ReceivedEvent) => await Of(run.Db.Events).ConfigureAwait(false),
            nameof(ReceivedState) => await Of(run.Db.States).ConfigureAwait(false),
            nameof(ReceivedDevice) => await Of(run.Db.Devices).ConfigureAwait(false),
            _ => await Of(run.Db.Locations).ConfigureAwait(false),
        };

        async Task<IReadOnlyList<ReceivedRow>> Of<T>(DbSet<T> set)
            where T : ReceivedRow => await set.Where(r => r.LinkId == run.Link && ids.Contains(r.Id)).ToListAsync(ct).ConfigureAwait(false);
    }

    private static Task<int> CountAsync(Run run, Type type, CancellationToken ct) => type.Name switch
    {
        nameof(ReceivedAlarm) => run.Db.Alarms.CountAsync(a => a.LinkId == run.Link && a.Open, ct),
        nameof(ReceivedState) => run.Db.States.CountAsync(a => a.LinkId == run.Link, ct),
        nameof(ReceivedDevice) => run.Db.Devices.CountAsync(a => a.LinkId == run.Link, ct),
        _ => run.Db.Locations.CountAsync(a => a.LinkId == run.Link, ct),
    };

    private static string KindOf(Type type) => type.Name switch
    {
        nameof(ReceivedAlarm) => ItemKinds.Alarm,
        nameof(ReceivedEvent) => ItemKinds.Event,
        nameof(ReceivedState) => ItemKinds.State,
        nameof(ReceivedDevice) => ItemKinds.Device,
        _ => ItemKinds.Location,
    };

    /// <summary>One batch on its way into the database.</summary>
    private sealed class Run(FederationDbContext db, Guid link, string way, bool past, IReadOnlySet<Guid> sites)
    {
        public FederationDbContext Db => db;

        public Guid Link => link;

        public string Way => way;

        /// <summary>Whether the log still tells what was before the session.</summary>
        public bool Past => past;

        public IReadOnlySet<Guid> Sites => sites;

        public long Lost { get; set; }

        public bool HasGap { get; set; }

        public long Skipped { get; set; }
    }
}
