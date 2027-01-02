using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Audit.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Maintenance.Internal.Storage;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Maintenance.Internal;

/// <summary>Starts, extends, ends and previews maintenance periods (spec MNT §5.1, §5.4).</summary>
internal sealed class MaintenanceService(
    IDbContextFactory<MaintenanceDbContext> dbFactory,
    MaintenanceStatus status,
    ImpactCalculator impact,
    ISessionRegistry sessions,
    IUserDirectory users,
    ILiveHubControl live,
    ISystemEventPublisher events,
    IAuditSink audit,
    TimeProvider clock,
    ILogger<MaintenanceService> logger) : IMaintenanceService, IAuditQueueStatistics, IAsyncDisposable
{
    /// <summary>What the audit did not take.</summary>
    private readonly AuditOutbox _later = new(audit, clock, ex => MaintenanceLog.AuditWaits(logger, ex), (action, lost) => MaintenanceLog.AuditLost(logger, action, lost));

    /// <inheritdoc />
    public AuditQueueBacklog Read() => _later.Read();

    public ValueTask DisposeAsync() => _later.DisposeAsync();

    private const int HistoryCursorVersion = 1;
    private static readonly TimeSpan _overdueInterval = TimeSpan.FromMinutes(30);

    // Site-wide periods of other nodes whose sessions are still to be closed here (one read at a time, STO §7.4).
    private readonly HashSet<Guid> _toClose = [];

    // Periods this node is starting: stored perhaps, but not yet in the status. A read must know them, or it misses that another node has ended one.
    private readonly ConcurrentDictionary<Guid, bool> _starting = [];

    public async Task<Result<MaintenanceImpact>> PreviewImpactAsync(MaintenanceScope scope, UserId actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var now = clock.GetUtcNow();
        var calculated = impact.Calculate(scope, now);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.ImpactTokens.Add(new ImpactTokenRecord { Token = token, Actor = actor.Value, ScopeHash = ScopeHash(scope), ExpiresAt = now + TimeSpan.FromMinutes(10) });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        return calculated with { ConfirmationToken = token };
    }

    public async Task<Result<MaintenancePeriod>> StartAsync(StartMaintenanceRequest request, UserId actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = clock.GetUtcNow();

        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length < 5)
        {
            return MaintenanceErrors.ReasonRequired();
        }

        if (!IsValidExpectedEnd(request.ExpectedEnd, now))
        {
            return MaintenanceErrors.ExpectedEndInvalid();
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        var tokenRow = await db.ImpactTokens.FindAsync([request.ImpactConfirmationToken], ct).ConfigureAwait(false);
        if (tokenRow is null || tokenRow.Actor != actor.Value || tokenRow.ScopeHash != ScopeHash(request.Scope) || tokenRow.ExpiresAt <= now)
        {
            return MaintenanceErrors.ConfirmationRequired();
        }

        var id = Guid.CreateVersion7();
        var record = new PeriodRecord
        {
            Id = id,
            Scope = MaintenanceJson.Scope(request.Scope),
            Reason = request.Reason.Trim(),
            StartedBy = actor.Value,
            StartedAt = now,
            ExpectedEnd = request.ExpectedEnd,
            AutoEnd = request.AutoEnd,
            Notifications = (short)request.Notifications,
            PauseAutomations = request.PauseNonSafetyAutomations,
            NotifyGroup = request.NotifyGroup?.Value,
            RowVersion = 1,
        };

        _starting[id] = true;
        Result<IReadOnlyList<MaintenancePeriod>> stored;
        try
        {
            stored = await StoreStartAsync(db, record, tokenRow, request.Scope, now, ct).ConfigureAwait(false);
        }
        finally
        {
            _starting.TryRemove(id, out _);
        }

        if (!stored.TryGetValue(out var superseded, out var refused))
        {
            return refused;
        }

        var period = ToDomain(record);
        foreach (var ended in superseded)
        {
            await PublishEndedAsync(ended, actor, ct).ConfigureAwait(false);
        }

        if (request.Scope.WholeSite)
        {
            await CloseSessionsAsync(id, ct).ConfigureAwait(false);
        }

        var displayName = DisplayNameOf(actor);
        await events.PublishAsync(
            "maintenance.started",
            new Dictionary<string, WpValue>
            {
                ["scope"] = WpValue.String(request.Scope.WholeSite ? "site" : string.Join(",", (request.Scope.Locations ?? []).Select(l => l.Value))),
                ["reason"] = WpValue.String(period.Reason),
                ["startedBy"] = WpValue.String(displayName),
                ["expectedEnd"] = WpValue.String(period.ExpectedEnd.ToString("O")),
            },
            relatedEntity: null,
            RecordOrigin.System,
            ct).ConfigureAwait(false);

        await audit.WriteAsync(
            new AuditRecord(
                new AuditAction("maintenance.started"),
                AuditOutcome.Success,
                AuditActor.User(actor.Value, displayName),
                [new AuditObjectRef("maintenance.period", id)],
                period.Reason,
                null,
                AuditSeverity.Sensitive),
            ct).ConfigureAwait(false);

        MaintenanceLog.Started(logger, id, actor.Value, request.Scope.WholeSite ? "site" : "location", period.ExpectedEnd, period.Reason);

        return period;
    }

    /// <summary>Stores a new period and puts it in force on this node.</summary>
    /// <returns>The periods it replaced, or why it does not start.</returns>
    private async Task<Result<IReadOnlyList<MaintenancePeriod>>> StoreStartAsync(MaintenanceDbContext db, PeriodRecord record, ImpactTokenRecord token,
        MaintenanceScope scope, DateTimeOffset now, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        db.ImpactTokens.Remove(token);
        db.Periods.Add(record);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Somebody used the token meanwhile.
            return MaintenanceErrors.ConfirmationRequired();
        }

        // Only now: from its first write to the table until this transaction ends, no node writes another period (the revision of the part is
        // locked, STO §7.4). Two nodes that start one at the same time do not both find that there is none.
        var others = await db.Periods.Where(p => p.EndedAt == null && p.Id != record.Id).ToListAsync(ct).ConfigureAwait(false);
        if (others.Any(o => Overlaps(MaintenanceJson.Scope(o.Scope), scope)))
        {
            return MaintenanceErrors.AlreadyActive(); // Rolled back.
        }

        var superseded = scope.WholeSite ? others : [];
        foreach (var existing in superseded)
        {
            existing.EndedAt = now;
            existing.EndedBy = record.StartedBy;
            existing.EndReason = (short)MaintenanceEndReason.Superseded;
            existing.RowVersion++;
        }

        db.Periods.UpdateRange(superseded);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);

        status.Apply(ToDomain(record));
        List<MaintenancePeriod> ended = [.. superseded.Select(ToDomain)];
        ended.ForEach(p => status.Apply(p));
        return ended;
    }

    public async Task<Result<MaintenancePeriod>> ExtendAsync(Guid id, DateTimeOffset newExpectedEnd, string? reason, UserId actor, long expectedVersion, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (!IsValidExpectedEnd(newExpectedEnd, now))
        {
            return MaintenanceErrors.ExpectedEndInvalid();
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var record = await db.Periods.FindAsync([id], ct).ConfigureAwait(false);
        if (record is null)
        {
            return MaintenanceErrors.NotFound(id);
        }

        if (record.EndedAt is not null)
        {
            return MaintenanceErrors.AlreadyEnded();
        }

        if (record.RowVersion != expectedVersion)
        {
            return VersionConflict(expectedVersion, record.RowVersion);
        }

        var extended = await db.Periods.Where(p => p.Id == id && p.EndedAt == null && p.RowVersion == expectedVersion)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.ExpectedEnd, newExpectedEnd).SetProperty(p => p.RowVersion, p => p.RowVersion + 1), ct).ConfigureAwait(false);
        if (extended == 0)
        {
            // Changed or ended since it was read, here or on another node.
            record = await db.Periods.AsNoTracking().SingleAsync(p => p.Id == id, ct).ConfigureAwait(false);
            return record.EndedAt is not null ? MaintenanceErrors.AlreadyEnded() : VersionConflict(expectedVersion, record.RowVersion);
        }

        record.ExpectedEnd = newExpectedEnd;
        record.RowVersion = expectedVersion + 1;
        var period = ToDomain(record);
        status.Apply(period);

        var displayName = DisplayNameOf(actor);
        await audit.WriteAsync(
            new AuditRecord(
                new AuditAction("maintenance.extended"),
                AuditOutcome.Success,
                AuditActor.User(actor.Value, displayName),
                [new AuditObjectRef("maintenance.period", id)],
                reason,
                null,
                AuditSeverity.Sensitive),
            ct).ConfigureAwait(false);

        MaintenanceLog.Extended(logger, id, newExpectedEnd);

        return period;
    }

    public async Task<Result<MaintenancePeriod>> EndAsync(Guid id, UserId actor, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        if (await EndAsync(db, db.Periods.Where(p => p.Id == id && p.EndedAt == null), id, actor, MaintenanceEndReason.Manual, ct).ConfigureAwait(false) is { } ended)
        {
            return ended;
        }

        return await db.Periods.AnyAsync(p => p.Id == id, ct).ConfigureAwait(false) ? MaintenanceErrors.AlreadyEnded() : MaintenanceErrors.NotFound(id);
    }

    public async Task<Page<MaintenancePeriod>> HistoryAsync(DateTimeOffset from, DateTimeOffset to, PageRequest page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(page);
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        // Filtered, ordered and paged in memory: the SQLite provider cannot translate relational comparisons on
        // DateTimeOffset columns, and the periods table (administrative maintenance windows) is never large enough
        // for that to matter against the real Postgres provider either.
        var all = await db.Periods.ToListAsync(ct).ConfigureAwait(false);
        var query = all.Where(p => p.StartedAt >= from && p.StartedAt <= to);

        if (!string.IsNullOrEmpty(page.Cursor) && CursorCodec.Decode(page.Cursor, HistoryCursorVersion).TryGetValue(out var decoded, out _)
            && DateTimeOffset.TryParse(decoded.KeyValues[0].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var lastStartedAt))
        {
            query = query.Where(p => p.StartedAt < lastStartedAt);
        }

        var records = query.OrderByDescending(p => p.StartedAt).Take(page.Limit + 1).ToList();
        var hasMore = records.Count > page.Limit;
        var items = records.Take(page.Limit).Select(ToDomain).ToList();
        var nextCursor = hasMore ? CursorCodec.Encode(HistoryCursorVersion, [items[^1].StartedAt], items[^1].Id) : null;

        return new Page<MaintenancePeriod>(items, nextCursor);
    }

    /// <summary>Restores active periods into <see cref="MaintenanceStatus"/> at start-up (spec MNT-U-015).</summary>
    public async Task RestoreAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var active = await db.Periods.Where(p => p.EndedAt == null).ToListAsync(ct).ConfigureAwait(false);
        status.Restore(active.Select(ToDomain));
    }

    /// <summary>
    /// Reads the periods again when another node changed them (spec MNT §5.1, STO §7.4), and does here what each node does: a site-wide period
    /// closes the live connections of this node, and the sessions it let in before it knew.
    /// </summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public async Task ReloadAsync(CancellationToken ct)
    {
        // The starting ones first: one that is in the status by now is found there.
        var known = _starting.Keys.ToList();
        known.AddRange(status.Active.Select(p => p.Id));
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.Periods.Where(p => p.EndedAt == null || known.Contains(p.Id)).ToListAsync(ct).ConfigureAwait(false);

        // The active ones first: when a site-wide period replaced others, there is no moment without any.
        foreach (var period in rows.Select(ToDomain).OrderByDescending(p => p.IsActive))
        {
            if (!status.Apply(period))
            {
                continue;
            }

            MaintenanceLog.Followed(logger, period.Id, period.IsActive, period.ExpectedEnd);
            if (period.IsActive && period.Scope.WholeSite && !known.Contains(period.Id))
            {
                _toClose.Add(period.Id);
            }
        }

        // A failure is thrown: the periods are then read again, and what is left is done then.
        foreach (var id in _toClose.ToList())
        {
            if (status.Active.Any(p => p.Id == id))
            {
                await CloseSessionsAsync(id, ct).ConfigureAwait(false);
            }

            _toClose.Remove(id);
        }
    }

    /// <summary>
    /// Does what is due for an active period (spec MNT §5.4): a reminder before the expected end; at the end the automatic end, or
    /// <c>maintenance.overdue</c> every 30 min. The database decides who does it, so each happens once, also when the timers move to another node or
    /// this one restarts; a period that was changed meanwhile is left alone.
    /// </summary>
    /// <param name="period">The period as this node knows it.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    internal async Task HandleTimeAsync(MaintenancePeriod period, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(period);
        var now = clock.GetUtcNow();
        if (now >= period.ExpectedEnd && period.AutoEnd)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            await EndAsync(db, Unchanged(db, period), period.Id, null, MaintenanceEndReason.AutoEnded, ct).ConfigureAwait(false);
            return;
        }

        if (DueNotice(period, now) is not { } due || !await ClaimNoticeAsync(period, due.At, now, ct).ConfigureAwait(false))
        {
            return;
        }

        if (due.Left is { } left)
        {
            await PublishAsync("maintenance.reminder", period, "minutesLeft", WpValue.Int((long)left.TotalMinutes), ct).ConfigureAwait(false);
            return;
        }

        await PublishAsync("maintenance.overdue", period, "expectedEnd", WpValue.String(period.ExpectedEnd.ToString("O")), ct).ConfigureAwait(false);
        MaintenanceLog.Overdue(logger, period.Id, period.ExpectedEnd);
    }

    /// <summary>The last reminder or overdue event whose time has come, sent or not: when it was due, and the time left for a reminder.</summary>
    private static (DateTimeOffset At, TimeSpan? Left)? DueNotice(MaintenancePeriod period, DateTimeOffset now)
    {
        if (now >= period.ExpectedEnd)
        {
            return (period.ExpectedEnd + (_overdueInterval * Math.Floor((now - period.ExpectedEnd) / _overdueInterval)), null);
        }

        var passed = MaintenancePolicy.Default.ReminderOffsets.Where(o => now >= period.ExpectedEnd - o).ToList();
        return passed.Count == 0 ? null : (period.ExpectedEnd - passed.Min(), passed.Min());
    }

    /// <summary>Notes that a notice is being sent, unless it was sent before.</summary>
    private async Task<bool> ClaimNoticeAsync(MaintenancePeriod period, DateTimeOffset due, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        if (await Unchanged(db, period).AsNoTracking().SingleOrDefaultAsync(ct).ConfigureAwait(false) is not { } row || row.LastNoticeAt >= due)
        {
            return false;
        }

        var last = row.LastNoticeAt;
        return await Unchanged(db, period).Where(p => p.LastNoticeAt == last)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.LastNoticeAt, now), ct).ConfigureAwait(false) > 0;
    }

    private static IQueryable<PeriodRecord> Unchanged(MaintenanceDbContext db, MaintenancePeriod period) =>
        db.Periods.Where(p => p.Id == period.Id && p.EndedAt == null && p.RowVersion == period.Version);

    /// <summary>Ends a period if <paramref name="which"/> still finds it; <see langword="null"/> when somebody was faster.</summary>
    private async Task<MaintenancePeriod?> EndAsync(MaintenanceDbContext db, IQueryable<PeriodRecord> which, Guid id, UserId? actor, MaintenanceEndReason reason,
        CancellationToken ct)
    {
        DateTimeOffset? now = clock.GetUtcNow();
        var by = actor?.Value;
        short? why = (short)reason;
        var ended = await which.ExecuteUpdateAsync(s => s.SetProperty(p => p.EndedAt, now).SetProperty(p => p.EndedBy, by).SetProperty(p => p.EndReason, why)
            .SetProperty(p => p.RowVersion, p => p.RowVersion + 1), ct).ConfigureAwait(false);
        if (ended == 0)
        {
            return null;
        }

        var period = ToDomain(await db.Periods.AsNoTracking().SingleAsync(p => p.Id == id, CancellationToken.None).ConfigureAwait(false));
        status.Apply(period);
        await PublishEndedAsync(period, actor, ct).ConfigureAwait(false);
        return period;
    }

    /// <summary>Closes the live connections of this node and every operation session without an exemption (spec MNT §5.1).</summary>
    private async Task CloseSessionsAsync(Guid id, CancellationToken ct)
    {
        // Closing("maintenance") first, so connected clients see the right reason before the session-revoked
        // event sink (fired by RevokeWhereAsync below) would otherwise close them with "sessionRevoked".
        // A session opened on another node a moment ago may not be known here yet: its connection stays until its revocation is read.
        var now = clock.GetUtcNow();
        var losing = sessions.ListActive(new SessionQuery())
            .Where(s => s.Side == SessionSide.Operation && !IsExemptSession(s, now)).Select(s => s.Id).ToHashSet();
        live.MaintenanceStarted(id => losing.Contains(id) || sessions.IsRevoked(id));
        var closed = await sessions.RevokeWhereAsync(s => s.Side == SessionSide.Operation && !IsExemptSession(s, now), "maintenance", ct).ConfigureAwait(false);
        MaintenanceLog.SessionsClosed(logger, closed, id);
    }

    private ValueTask PublishAsync(string kind, MaintenancePeriod period, string name, WpValue value, CancellationToken ct) => events.PublishAsync(
        kind, new Dictionary<string, WpValue> { ["id"] = WpValue.String(period.Id.ToString()), [name] = value }, relatedEntity: null, RecordOrigin.System, ct);

    /// <summary>One site-wide period at a time, and one for a location (spec MNT §5.1). Site-wide and locations do not exclude each other here.</summary>
    private static bool Overlaps(MaintenanceScope active, MaintenanceScope requested) =>
        active.WholeSite || requested.WholeSite
            ? active.WholeSite && requested.WholeSite
            : (active.Locations ?? []).Any((requested.Locations ?? []).Contains);

    private static Error VersionConflict(long expected, long actual) =>
        CommonErrors.VersionConflict(expected.ToString(CultureInfo.InvariantCulture), actual.ToString(CultureInfo.InvariantCulture));

    private bool IsExemptSession(Session session, DateTimeOffset now) =>
        users.Get(session.UserId).TryGetValue(out var user, out _) && impact.IsExempt(user, now);

    private string DisplayNameOf(UserId id) => users.Get(id).TryGetValue(out var user, out _) ? user.DisplayName : id.Value.ToString();

    private async Task PublishEndedAsync(MaintenancePeriod period, UserId? actor, CancellationToken ct)
    {
        // The period has ended: this is written first, also when nobody waits for the answer any more, and an audit that fails stops nothing. The record waits then.
        var auditActor = actor is { } a ? AuditActor.User(a.Value, DisplayNameOf(a)) : AuditActor.System("maintenance");
        var reason = period.EndReason!.Value switch
        {
            MaintenanceEndReason.Manual => "manual",
            MaintenanceEndReason.AutoEnded => "autoEnded",
            MaintenanceEndReason.Superseded => "superseded",
            var other => throw new InvalidOperationException($"The end reason {other} has no name in the audit."),
        };
        var record = new AuditRecord(
            new AuditAction("maintenance.ended"),
            AuditOutcome.Success,
            auditActor,
            [new AuditObjectRef("maintenance.period", period.Id)],
            null,
            JsonSerializer.SerializeToElement(new { reason }),
            AuditSeverity.Sensitive,
            null,
            clock.GetUtcNow());
        try
        {
            await audit.WriteAsync(record, CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // whatever goes wrong there, the period has ended and its record is tried again
        catch (Exception ex)
#pragma warning restore CA1031
        {
            MaintenanceLog.AuditWaits(logger, ex);
            _later.Add(record);
        }

        await events.PublishAsync(
            "maintenance.ended",
            new Dictionary<string, WpValue> { ["id"] = WpValue.String(period.Id.ToString()), ["endReason"] = WpValue.String(period.EndReason!.Value.ToString()) },
            relatedEntity: null,
            RecordOrigin.System,
            ct).ConfigureAwait(false);

        MaintenanceLog.Ended(logger, period.Id, period.EndReason!.Value);
    }

    private static bool IsValidExpectedEnd(DateTimeOffset expectedEnd, DateTimeOffset now) =>
        expectedEnd > now + MaintenancePolicy.MinDuration && expectedEnd <= now + MaintenancePolicy.Default.MaxDuration;

    private static string ScopeHash(MaintenanceScope scope)
    {
        var text = scope.WholeSite ? "site" : string.Join(",", (scope.Locations ?? []).Select(l => l.Value).OrderBy(g => g));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private static MaintenancePeriod ToDomain(PeriodRecord record) => new(
        record.Id,
        MaintenanceJson.Scope(record.Scope),
        record.Reason,
        UserId.From(record.StartedBy),
        record.StartedAt,
        record.ExpectedEnd,
        record.AutoEnd,
        (MaintenanceNotificationMode)record.Notifications,
        record.PauseAutomations,
        record.NotifyGroup is { } g ? UserGroupId.From(g) : null,
        record.EndedAt,
        record.EndedBy is { } eb ? UserId.From(eb) : null,
        record.EndReason is { } er ? (MaintenanceEndReason)er : null,
        record.RowVersion);
}

/// <summary>
/// Reminds, auto-ends and re-raises overdue periods (spec MNT §5.4), on the node that holds the lease. Active periods must already be restored into
/// <see cref="MaintenanceStatus"/> (<see cref="MaintenanceService.RestoreAsync"/>, run as a start-up task before this
/// service's phase) before the first tick.
/// </summary>
internal sealed class MaintenanceTimerService(MaintenanceService service, MaintenanceStatus status, ILeaseGate gate, TimeProvider clock, ILogger<MaintenanceTimerService> logger)
    : BackgroundService
{
    /// <summary>The lease (spec CLU §5).</summary>
    public const string LeaseName = "maintenance-timers";

    private static readonly TimeSpan _tick = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var lost = await gate.WaitUntilHeldAsync(LeaseName, stoppingToken).ConfigureAwait(false);
                using var held = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lost);
                using var timer = new PeriodicTimer(_tick, clock);
                while (await timer.WaitForNextTickAsync(held.Token).ConfigureAwait(false))
                {
                    await TickAsync(held.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // The node stops, or the lease is lost: wait for it again.
            }
#pragma warning disable CA1031 // The lease manager failed: the loop must go on, else no period ever ends by itself again.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                MaintenanceLog.TimerFailed(logger, ex, null);
                await Task.Delay(_tick, clock, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        foreach (var period in status.Active)
        {
            try
            {
                await service.HandleTimeAsync(period, ct).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // One period, or a database that is away for a moment, must not stop the timers.
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
                MaintenanceLog.TimerFailed(logger, ex, period.Id);
            }
        }
    }
}
