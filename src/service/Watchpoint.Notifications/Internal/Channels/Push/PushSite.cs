using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal.Storage;

namespace Watchpoint.Notifications.Internal.Channels.Push;

/// <summary>The site as the relay knows it, and how the relay answered the last time.</summary>
/// <param name="SiteId">The site.</param>
/// <param name="Relays">The addresses of the relay, the best one first.</param>
/// <param name="RegisteredAt">When the site registered.</param>
/// <param name="Problem">A code of <c>notifications.push.*</c>, or <see langword="null"/> when all is well.</param>
/// <param name="ProblemSince">Since when.</param>
/// <param name="ThrottledAt">When a message was last refused because there were too many.</param>
internal sealed record RelaySite(string SiteId, IReadOnlyList<Uri> Relays, DateTimeOffset RegisteredAt, string? Problem, DateTimeOffset? ProblemSince, DateTimeOffset? ThrottledAt);

/// <summary>
/// The registration of this site at the push relay (spec PSH §3.1, §4.2), one row for all nodes. Every signed call goes through here, so that the site
/// knows how it stands with the relay.
/// </summary>
internal sealed class PushSite(IDbContextFactory<NotificationsDbContext> factory, RelayClient relay, NotificationConfigStore config, IAuditSink audit, TimeProvider time, ILogger<PushSite> logger)
{
    /// <summary>The name of the channel that the registration makes.</summary>
    public const string Instance = "push-default";

    public bool Configured => relay.Configured is not null;

    public async Task<RelaySite?> GetAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.PushSites.AsNoTracking().FirstOrDefaultAsync(ct).ConfigureAwait(false) is { } row
            ? new RelaySite(row.SiteId, [.. NotificationsJson.Deserialize<List<string>>(row.Relays)!.Select(RelayClient.Address).OfType<Uri>()], row.RegisteredAt, row.Problem, row.ProblemSince, row.ThrottledAt)
            : null;
    }

    /// <summary>Registers the site with a code of the licensing portal, or registers it again.</summary>
    public async Task<Result<RelaySite>> RegisterAsync(string code, UserId by, CancellationToken ct)
    {
        if (relay.Configured is not { } configured)
        {
            return Error.Unprocessable(NotificationErrors.PushNoRelay);
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            return Error.Unprocessable(NotificationErrors.PushCodeRefused);
        }

        var asked = await relay.AskAsync<RegisterCall, RegisterAnswer>([configured], "/v1/sites/register", null, new RegisterCall(code.Trim()), ct).ConfigureAwait(false);
        if (!asked.TryGetValue(out var answer, out var error))
        {
            return error.Code.Value == NotificationErrors.PushPhoneInvalid ? Error.Unprocessable(NotificationErrors.PushCodeRefused) : error; // No code at all.
        }

        if (string.IsNullOrEmpty(answer.SiteId))
        {
            return Error.Unavailable(NotificationErrors.PushUnreachable);
        }

        var told = (answer.Endpoints ?? []).Select(RelayClient.Address).OfType<Uri>().ToList();
        var now = time.GetUtcNow();

        // The relay has the registration: whoever asked may leave, the site still has to know it.
        await using (var db = await factory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false))
        {
            await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None).ConfigureAwait(false);
            var row = await db.PushSites.AsTracking().FirstOrDefaultAsync(CancellationToken.None).ConfigureAwait(false);
            if (row is null)
            {
                row = new PushSiteRecord { Id = PushSiteRecord.Only };
                db.PushSites.Add(row);
            }

            (row.Relays, row.RegisteredAt, row.Problem, row.ProblemSince) = (NotificationsJson.Serialize((told.Count > 0 ? told : [configured]).ConvertAll(u => u.ToString())), now, null, null);
            if (row.SiteId == answer.SiteId)
            {
                // Which phones the relay still has, it says: after a licence that was taken back, none.
                await db.PushPhones.Where(p => p.RelayToken != null).ExecuteUpdateAsync(s => s.SetProperty(p => p.RenewedAt, DateTimeOffset.UnixEpoch), CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                row.SiteId = answer.SiteId;
                await db.PushRemovals.ExecuteDeleteAsync(CancellationToken.None).ConfigureAwait(false);
                await db.PushPhones.ExecuteUpdateAsync(s => s.SetProperty(p => p.RelayToken, (string?)null), CancellationToken.None).ConfigureAwait(false);
            }

            await db.PushPhones.Where(p => p.RelayToken == null).ExecuteUpdateAsync(s => s.SetProperty(p => p.NextAttemptAt, now).SetProperty(p => p.Attempts, 0), CancellationToken.None).ConfigureAwait(false);
            await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        // Before anything else that may fail: the site is registered.
        try
        {
            await audit.WriteAsync(new AuditRecord(new AuditAction("notifications.push.registered"), AuditOutcome.Success, AuditActor.User(by.Value, by.Value.ToString()), [], null, null), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            NotificationsLog.PushNotAudited(logger, ex, by.Value); // It is registered all the same.
        }

        // The channel comes with the registration. One that is there stays as it is, also switched off.
        if (!(await config.GetAsync(CancellationToken.None).ConfigureAwait(false)).Channels.Values.Any(c => c.Document.Kind == ChannelKind.Push))
        {
            static string Free(Snapshot s) => s.Channels.ContainsKey(Instance) ? Instance + "-" + Guid.NewGuid().ToString("N")[..6] : Instance;
            var name = Free(await config.GetAsync(CancellationToken.None).ConfigureAwait(false));
            var saved = await config.SaveChannelAsync(Guid.CreateVersion7(), new ChannelDocument(name, ChannelKind.Push, Push: new PushSettings()),
                s => s.Channels.Values.Any(c => c.Document.Kind == ChannelKind.Push) ? Error.Conflict(NotificationErrors.ChannelInvalid) : null, CancellationToken.None).ConfigureAwait(false);
            if (!saved.IsSuccess && saved.Error.Code.Value != NotificationErrors.ChannelInvalid)
            {
                return saved.Error;
            }
        }

        return (await GetAsync(CancellationToken.None).ConfigureAwait(false))!;
    }

    /// <summary>Asks the relay in the name of the site, and notes how it stands with it.</summary>
    /// <param name="path">The path.</param>
    /// <param name="call">The body.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="alsoWhenRefused">Whether the relay takes it also from a site that it refuses: then success says only that it can be reached.</param>
    /// <returns>The answer.</returns>
    public async Task<Result<TAnswer>> AskAsync<TCall, TAnswer>(string path, TCall call, CancellationToken ct, bool alsoWhenRefused = false)
        where TAnswer : class
    {
        if (await GetAsync(ct).ConfigureAwait(false) is not { } site)
        {
            return Error.Unprocessable(NotificationErrors.PushNotRegistered);
        }

        var asked = await relay.AskAsync<TCall, TAnswer>(site.Relays, path, site.SiteId, call, ct).ConfigureAwait(false);

        if (asked.IsSuccess && alsoWhenRefused && site.Problem != NotificationErrors.PushUnreachable)
        {
            return asked;
        }

        // What is wrong with one phone is not about the site.
        await NoteAsync(asked.IsSuccess || asked.Error.Code.Value is NotificationErrors.PushTooManyPhones or NotificationErrors.PushPhoneInvalid ? null : asked.Error.Code.Value, ct).ConfigureAwait(false);
        return asked;
    }

    /// <summary>Looks whether the relay answers: a site that sends nothing would not see that it is away.</summary>
    public async Task LookAsync(CancellationToken ct)
    {
        if (await GetAsync(ct).ConfigureAwait(false) is not { Problem: null or NotificationErrors.PushUnreachable } site)
        {
            return; // Another problem goes with the next signed call only.
        }

        await NoteAsync(await relay.AnswersAsync(site.Relays, ct).ConfigureAwait(false) ? null : NotificationErrors.PushUnreachable, ct).ConfigureAwait(false);
    }

    /// <summary>Notes that the relay, or Apple or Google, took no more messages.</summary>
    public async Task NoteThrottledAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var now = time.GetUtcNow();
        await db.PushSites.ExecuteUpdateAsync(s => s.SetProperty(p => p.ThrottledAt, now), ct).ConfigureAwait(false);
    }

    private async Task NoteAsync(string? problem, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var since = problem is null ? (DateTimeOffset?)null : time.GetUtcNow();
        if (await db.PushSites.Where(s => s.Problem != problem)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Problem, problem).SetProperty(p => p.ProblemSince, since), ct).ConfigureAwait(false) == 0)
        {
            return;
        }

        if (problem is null)
        {
            NotificationsLog.PushWell(logger);
        }
        else
        {
            NotificationsLog.PushProblem(logger, problem);
        }
    }
}
