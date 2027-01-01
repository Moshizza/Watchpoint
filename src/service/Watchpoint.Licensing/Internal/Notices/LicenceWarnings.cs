using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Licensing.Internal.Validation;

namespace Watchpoint.Licensing.Internal.Notices;

/// <summary>One channel of one person, or one webhook endpoint.</summary>
/// <param name="Key">Its name in the table of what was told: ids, no address.</param>
/// <param name="Person">The person; <see langword="null"/> for an endpoint.</param>
/// <param name="Channel">The channel.</param>
/// <param name="Webhook">The endpoint.</param>
/// <param name="Problem">Why nothing can be sent now; <see langword="null"/> when nothing is in the way.</param>
internal sealed record WarningTarget(string Key, WarnedPerson? Person, WarningChannelKind Channel, string? Webhook, string? Problem)
{
    public const string NoChannel = "noChannel", NoRoom = "noRoom", NoAddress = "noAddress", NotVerified = "notVerified";
}

/// <summary>What the page shows of a target: the last warning and the last test.</summary>
internal sealed record WarningView(WarningTarget Target, WarningOutcome? Warning, WarningOutcome? Test);

/// <summary>
/// Warns the people the site chose about the licence (spec LIC §10). Each step is one request of the notifications for each person and channel, whose id comes from the
/// cause: one is sent, whichever node asks. While nobody can be reached nothing is stored: it is tried every minute as long as it is true.
/// </summary>
internal sealed class LicenceWarnings(IDbContextFactory<LicensingDbContext> dbFactory, WarningSettingsStore store, ILicenceGate gate, IAuditSink audit, TimeProvider time,
    ILogger<LicenceWarnings> logger, ILicenceWarningPort? port = null, LicenceRecords? records = null) : ILicenceWarningsDue
{
    /// <summary>How often a test can be sent.</summary>
    public static readonly TimeSpan TestEvery = TimeSpan.FromMinutes(1);

    /// <summary>How long it is kept what was told: longer than the longest step and the longest time of grace.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromDays(200);

    private const string Test = "test";

    private readonly HashSet<Guid> _failed = [];

    // The time of the licence, which does not go back with the clock of the server.
    private DateTimeOffset Now => records?.Clock.Now ?? time.GetUtcNow();

    public async Task RunOnceAsync(CancellationToken ct)
    {
        if (port is null)
        {
            return;
        }

        var settings = (await store.GetAsync(ct).ConfigureAwait(false)).Settings;
        var now = Now;
        var status = gate.Status;
        if (settings.Recipients.Count + settings.Webhooks.Count == 0 || WarningDue.Of(status, now, settings).ToList() is not { Count: > 0 } due)
        {
            return;
        }

        var targets = (await TargetsAsync(port, settings, ct).ConfigureAwait(false)).Where(t => t.Problem is null).ToList();
        var causes = due.ConvertAll(d => d.Cause);
        List<WarningToldRecord> told;
        await using (var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            told = await db.WarningsTold.AsNoTracking().Where(w => causes.Contains(w.Cause)).ToListAsync(ct).ConfigureAwait(false);
        }

        // Who manages the licence has the notice of this step already, perhaps over the same channel.
        var notices = await port.OutcomesAsync(due.ConvertAll(d => d.Notice), ct).ConfigureAwait(false);
        var licence = status.Licence is { Version: > 0 } known ? known.LicenceId : null;
        var behind = records?.Clock.Behind ?? TimeSpan.Zero;
        foreach (var (what, target) in due.SelectMany(d => targets.Select(t => (d, t))))
        {
            if (told.Exists(w => w.Cause == what.Cause && w.Target == target.Key && w.ToldAt >= what.Since))
            {
                continue;
            }

            var id = LicenceDue.IdOf($"warning|{what.Cause}|{what.Step}|{target.Key}");
            var request = target.Person is { } person && notices.Any(n => n.Request == what.Notice && n.Person == person.Recipient.Id && n.Channel == target.Channel) ? what.Notice : id;

            // People read a date by the clock of the server, which may be behind the time of the licence.
            var until = what.Kind == LicenceNoticeKind.Grace ? what.Until - behind : what.Until;
            if (request == what.Notice || await TrySendAsync(port, new LicenceWarning(id, target.Person?.Recipient, target.Channel, target.Webhook, what.Kind, what.Problem, until, licence), ct).ConfigureAwait(false))
            {
                await NoteAsync(new WarningToldRecord { Id = id, Cause = what.Cause, Target = target.Key, RequestId = request, ToldAt = now }, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Sends a test to everybody who can be reached, the same way as a warning.</summary>
    public async Task<Result> TestAsync(UserId user, CancellationToken ct)
    {
        var settings = (await store.GetAsync(ct).ConfigureAwait(false)).Settings;
        var targets = port is null ? [] : await TargetsAsync(port, settings, ct).ConfigureAwait(false);
        var now = Now;
        var since = now - TestEvery;
        await using (var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            if ((await db.WarningsTold.Where(w => w.Cause == Test).Select(w => w.ToldAt).ToListAsync(ct).ConfigureAwait(false)).Exists(at => at > since && at <= now))
            {
                return Error.Conflict(LicensingErrors.WarningsTestTooSoon);
            }
        }

        // Two nodes asked in the same minute make one.
        var minute = (now.UtcTicks / TestEvery.Ticks).ToString(CultureInfo.InvariantCulture);
        var sent = 0;
        foreach (var target in targets.Where(t => t.Problem is null))
        {
            var id = LicenceDue.IdOf($"{Test}|{minute}|{target.Key}");
            await port!.SendAsync(new LicenceWarning(id, target.Person?.Recipient, target.Channel, target.Webhook, null), ct).ConfigureAwait(false);
            await NoteAsync(new WarningToldRecord { Id = id, Cause = Test, Target = target.Key, RequestId = id, ToldAt = now }, ct).ConfigureAwait(false);
            sent++;
        }

        using var details = JsonDocument.Parse(new JsonObject { ["sent"] = sent, ["notReachable"] = targets.Count - sent }.ToJsonString());
        await audit.WriteAsync(new AuditRecord(new AuditAction("licence.warningsTested"), AuditOutcome.Success, AuditActor.User(user.Value, user.ToString()), [], null,
            details.RootElement.Clone()), CancellationToken.None).ConfigureAwait(false);
        return Result.Success();
    }

    /// <summary>Everybody who was chosen with the last warning and the last test, and the channels that can send.</summary>
    public async Task<(VersionedWarnings Settings, IReadOnlyList<WarningChannel> Channels, IReadOnlyList<string> Names, IReadOnlyList<WarnedPerson> People, IReadOnlyList<WarningView> Views)> ViewAsync(CancellationToken ct)
    {
        var settings = await store.GetAsync(ct).ConfigureAwait(false);
        if (port is null)
        {
            return (settings, [], [.. settings.Settings.Recipients.Select(_ => string.Empty)], [], []);
        }

        var channels = await port.ChannelsAsync(ct).ConfigureAwait(false);
        var people = await port.PeopleAsync(settings.Settings.Recipients, ct).ConfigureAwait(false);
        var targets = Targets(settings.Settings, people, channels);
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.WarningsTold.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        var latest = rows.GroupBy(r => (r.Target, IsTest: r.Cause == Test)).ToDictionary(g => g.Key, g => g.MaxBy(r => r.ToldAt)!.RequestId);
        var keys = targets.Select(t => t.Key).ToHashSet(StringComparer.Ordinal);
        var outcomes = (await port.OutcomesAsync([.. latest.Where(l => keys.Contains(l.Key.Target)).Select(l => l.Value).Distinct()], ct).ConfigureAwait(false)).ToLookup(o => o.Request);
        WarningOutcome? Last(WarningTarget target, bool test) => latest.TryGetValue((target.Key, test), out var request)
            ? outcomes[request].FirstOrDefault(o => o.Channel == target.Channel && (target.Person is { } p ? o.Person == p.Recipient.Id : o.Address == target.Webhook))
            : null;
        return (settings, channels, await port.NamesAsync(settings.Settings.Recipients, ct).ConfigureAwait(false), people, [.. targets.Select(t => new WarningView(t, Last(t, false), Last(t, true)))]);
    }

    /// <inheritdoc />
    public async ValueTask<bool> IsStillDueAsync(Guid request, CancellationToken ct)
    {
        var status = gate.Status;
        if (status.State == LicenceState.Unknown)
        {
            return true;
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var cause = await db.WarningsTold.Where(w => w.RequestId == request && w.Cause != Test).Select(w => w.Cause).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (cause is null || (Enum.TryParse<LicenceIssueKind>(cause.Split('|')[0], out var kind) && (Findings.OfNode(kind) || kind == LicenceIssueKind.StateUnknown)))
        {
            return true; // Perhaps another node sees it.
        }

        return WarningDue.Of(status, Now, WarningDue.Everything).Any(d => d.Cause == cause);
    }

    /// <summary>Forgets what was told so long ago that no step can ask for it.</summary>
    public async Task ForgetAsync(CancellationToken ct)
    {
        var before = Now - Kept;
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var old = (await db.WarningsTold.Select(w => new { w.Id, w.ToldAt }).ToListAsync(ct).ConfigureAwait(false)).Where(w => w.ToldAt < before).Select(w => w.Id).ToList();
        await db.WarningsTold.Where(w => old.Contains(w.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<WarningTarget>> TargetsAsync(ILicenceWarningPort port, LicenceWarningSettings settings, CancellationToken ct) =>
        Targets(settings, await port.PeopleAsync(settings.Recipients, ct).ConfigureAwait(false), await port.ChannelsAsync(ct).ConfigureAwait(false));

    private static List<WarningTarget> Targets(LicenceWarningSettings settings, IReadOnlyList<WarnedPerson> people, IReadOnlyList<WarningChannel> channels)
    {
        string? Blocked(WarningChannelKind kind, string? hook = null) => channels.FirstOrDefault(c => c.Kind == kind && (hook is null || c.Instance == hook)) switch
        {
            null => WarningTarget.NoChannel,
            { Room: false } => WarningTarget.NoRoom,
            _ => null,
        };
        string? Problem(WarningChannelKind channel, WarningAddress address) =>
            Blocked(channel) ?? (address == WarningAddress.Missing ? WarningTarget.NoAddress
            : address == WarningAddress.NotVerified ? WarningTarget.NotVerified : null);
        var targets = new List<WarningTarget>();
        foreach (var person in people.Where(p => p.Problem is null))
        {
            var key = $"{person.Recipient.Kind}:{person.Recipient.Id:N}|";
            if (settings.Email)
            {
                targets.Add(new WarningTarget(key + nameof(WarningChannelKind.Email), person, WarningChannelKind.Email, null, Problem(WarningChannelKind.Email, person.Email)));
            }

            if (settings.Sms)
            {
                targets.Add(new WarningTarget(key + nameof(WarningChannelKind.Sms), person, WarningChannelKind.Sms, null, Problem(WarningChannelKind.Sms, person.Sms)));
            }
        }

        targets.AddRange(settings.Webhooks.Select(hook => new WarningTarget($"{nameof(WarningChannelKind.Webhook)}:{hook}", null, WarningChannelKind.Webhook, hook,
            Blocked(WarningChannelKind.Webhook, hook))));
        return targets;
    }

    private async Task NoteAsync(WarningToldRecord row, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.WarningsTold.Add(row);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException) when (!ct.IsCancellationRequested)
        {
            // Another node was faster with the same one; otherwise it is asked again in a minute, and the id makes one of it.
        }
    }

    // One that cannot be handed over does not keep the others from it; the log says so once.
    private async Task<bool> TrySendAsync(ILicenceWarningPort port, LicenceWarning warning, CancellationToken ct)
    {
        try
        {
            await port.SendAsync(warning, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (_failed.Add(warning.Id))
            {
                LicensingLog.WarningNotSent(logger, ex);
            }

            return false;
        }
    }
}
