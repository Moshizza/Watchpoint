using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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
    ILogger<MaintenanceService> logger) : IMaintenanceService
{
    private const int HistoryCursorVersion = 1;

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

        db.ImpactTokens.Remove(tokenRow);

        var activePeriods = await db.Periods.Where(p => p.EndedAt == null).ToListAsync(ct).ConfigureAwait(false);
        var requestedLocations = request.Scope.Locations ?? [];

        if (request.Scope.WholeSite)
        {
            if (activePeriods.Any(p => MaintenanceJson.Scope(p.Scope).WholeSite))
            {
                return MaintenanceErrors.AlreadyActive();
            }
        }
        else
        {
            foreach (var existing in activePeriods.Where(p => !MaintenanceJson.Scope(p.Scope).WholeSite))
            {
                var existingLocations = MaintenanceJson.Scope(existing.Scope).Locations ?? [];
                if (existingLocations.Any(requestedLocations.Contains))
                {
                    return MaintenanceErrors.AlreadyActive();
                }
            }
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
        db.Periods.Add(record);

        var superseded = new List<PeriodRecord>();
        if (request.Scope.WholeSite)
        {
            foreach (var existing in activePeriods.Where(p => !MaintenanceJson.Scope(p.Scope).WholeSite))
            {
                existing.EndedAt = now;
                existing.EndedBy = actor.Value;
                existing.EndReason = (short)MaintenanceEndReason.Superseded;
                superseded.Add(existing);
            }
        }

        db.Periods.UpdateRange(superseded);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var period = ToDomain(record);
        status.Apply(period);
        foreach (var s in superseded)
        {
            var endedPeriod = ToDomain(s);
            status.Apply(endedPeriod);
            await PublishEndedAsync(endedPeriod, actor, ct).ConfigureAwait(false);
        }

        var closedCount = 0;
        if (request.Scope.WholeSite)
        {
            // Closing("maintenance") first, so connected clients see the right reason before the session-revoked
            // event sink (fired by RevokeWhereAsync below) would otherwise close them with "sessionRevoked".
            // ILiveHubControl.MaintenanceStarted() currently exempts by ClientKind, not SessionSide: configuration-
            // side desktop sessions are also closed today (spec MNT §5.1 wants operation-side only; API §8.6's own
            // live connections don't carry SessionSide yet to filter on it, a gap outside this module to fix).
            live.MaintenanceStarted();
            closedCount = await sessions.RevokeWhereAsync(s => s.Side == SessionSide.Operation && !IsExemptSession(s, now), "maintenance", ct).ConfigureAwait(false);
            MaintenanceLog.SessionsClosed(logger, closedCount, id);
        }

        var displayName = DisplayNameOf(actor);
        await events.PublishAsync(
            "maintenance.started",
            new Dictionary<string, WpValue>
            {
                ["scope"] = WpValue.String(request.Scope.WholeSite ? "site" : string.Join(",", requestedLocations.Select(l => l.Value))),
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
            return CommonErrors.VersionConflict(expectedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), record.RowVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        record.ExpectedEnd = newExpectedEnd;
        record.RowVersion++;
        db.Periods.Update(record);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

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
        var record = await db.Periods.FindAsync([id], ct).ConfigureAwait(false);
        if (record is null)
        {
            return MaintenanceErrors.NotFound(id);
        }

        if (record.EndedAt is not null)
        {
            return MaintenanceErrors.AlreadyEnded();
        }

        var now = clock.GetUtcNow();
        record.EndedAt = now;
        record.EndedBy = actor.Value;
        record.EndReason = (short)MaintenanceEndReason.Manual;
        record.RowVersion++;
        db.Periods.Update(record);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var period = ToDomain(record);
        status.Apply(period);
        await PublishEndedAsync(period, actor, ct).ConfigureAwait(false);

        return period;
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

    /// <summary>Ends an overdue period automatically, or raises <c>maintenance.overdue</c> when <see cref="MaintenancePeriod.AutoEnd"/> is off.</summary>
    internal async Task HandleOverdueAsync(MaintenancePeriod period, CancellationToken ct)
    {
        if (period.AutoEnd)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var record = await db.Periods.FindAsync([period.Id], ct).ConfigureAwait(false);
            if (record is null || record.EndedAt is not null)
            {
                return;
            }

            var now = clock.GetUtcNow();
            record.EndedAt = now;
            record.EndedBy = null;
            record.EndReason = (short)MaintenanceEndReason.AutoEnded;
            record.RowVersion++;
            db.Periods.Update(record);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            var ended = ToDomain(record);
            status.Apply(ended);
            await PublishEndedAsync(ended, actor: null, ct).ConfigureAwait(false);
            return;
        }

        await events.PublishAsync(
            "maintenance.overdue",
            new Dictionary<string, WpValue> { ["id"] = WpValue.String(period.Id.ToString()), ["expectedEnd"] = WpValue.String(period.ExpectedEnd.ToString("O")) },
            relatedEntity: null,
            RecordOrigin.System,
            ct).ConfigureAwait(false);
        MaintenanceLog.Overdue(logger, period.Id, period.ExpectedEnd);
    }

    /// <summary>Sends a reminder as the <c>maintenance.reminder</c> system event (NOT, M5, does not exist yet).</summary>
    internal async ValueTask SendReminderAsync(MaintenancePeriod period, TimeSpan minutesLeft, CancellationToken ct) =>
        await events.PublishAsync(
            "maintenance.reminder",
            new Dictionary<string, WpValue> { ["id"] = WpValue.String(period.Id.ToString()), ["minutesLeft"] = WpValue.Int((long)minutesLeft.TotalMinutes) },
            relatedEntity: null,
            RecordOrigin.System,
            ct).ConfigureAwait(false);

    private bool IsExemptSession(Session session, DateTimeOffset now) =>
        users.Get(session.UserId).TryGetValue(out var user, out _) && impact.IsExempt(user, now);

    private string DisplayNameOf(UserId id) => users.Get(id).TryGetValue(out var user, out _) ? user.DisplayName : id.Value.ToString();

    private async Task PublishEndedAsync(MaintenancePeriod period, UserId? actor, CancellationToken ct)
    {
        await events.PublishAsync(
            "maintenance.ended",
            new Dictionary<string, WpValue> { ["id"] = WpValue.String(period.Id.ToString()), ["endReason"] = WpValue.String(period.EndReason!.Value.ToString()) },
            relatedEntity: null,
            RecordOrigin.System,
            ct).ConfigureAwait(false);

        var auditActor = actor is { } a ? AuditActor.User(a.Value, DisplayNameOf(a)) : AuditActor.System("maintenance");
        await audit.WriteAsync(
            new AuditRecord(
                new AuditAction("maintenance.ended"),
                AuditOutcome.Success,
                auditActor,
                [new AuditObjectRef("maintenance.period", period.Id)],
                null,
                null,
                AuditSeverity.Sensitive),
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
/// Reminds, auto-ends and re-raises overdue periods (spec MNT §5.4). Active periods must already be restored into
/// <see cref="MaintenanceStatus"/> (<see cref="MaintenanceService.RestoreAsync"/>, run as a start-up task before this
/// service's phase) before the first tick.
/// </summary>
internal sealed class MaintenanceTimerService(MaintenanceService service, MaintenanceStatus status, TimeProvider clock) : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan OverdueInterval = TimeSpan.FromMinutes(30);

    private readonly HashSet<(Guid Id, TimeSpan Offset)> _remindersSent = [];
    private readonly Dictionary<Guid, DateTimeOffset> _lastOverdueAt = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Tick, clock);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await TickAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        foreach (var period in status.Active)
        {
            foreach (var offset in MaintenancePolicy.Default.ReminderOffsets)
            {
                if (now >= period.ExpectedEnd - offset && now < period.ExpectedEnd && _remindersSent.Add((period.Id, offset)))
                {
                    await service.SendReminderAsync(period, offset, ct).ConfigureAwait(false);
                }
            }

            if (now < period.ExpectedEnd)
            {
                continue;
            }

            if (_lastOverdueAt.TryGetValue(period.Id, out var last) && now - last < OverdueInterval && !period.AutoEnd)
            {
                continue;
            }

            _lastOverdueAt[period.Id] = now;
            await service.HandleOverdueAsync(period, ct).ConfigureAwait(false);
        }

        var activeIds = status.Active.Select(p => p.Id).ToHashSet();
        _remindersSent.RemoveWhere(e => !activeIds.Contains(e.Id));
        foreach (var staleId in _lastOverdueAt.Keys.Where(id => !activeIds.Contains(id)).ToList())
        {
            _lastOverdueAt.Remove(staleId);
        }
    }
}
