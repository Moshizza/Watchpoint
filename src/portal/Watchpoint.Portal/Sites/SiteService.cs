using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Audit;
using Watchpoint.Portal.Storage;
using Watchpoint.Portal.Web;

namespace Watchpoint.Portal.Sites;

/// <summary><paramref name="OpenFlags"/> only for the staff.</summary>
internal sealed record InstallationView(
    string Id, string Name, string? Country, Guid CustomerId, string CustomerName, DateTimeOffset FirstSeenAt, DateTimeOffset? LastCheckInAt, bool Duplicate, int? OpenFlags);

internal sealed record FlagView(Guid Id, string InstallationId, string SiteName, string CustomerName, FlagKind Kind, JsonElement Reason, DateTimeOffset RaisedAt);

internal sealed record FlagClosing(string Remark);

/// <summary>A person's decision that an installation runs twice, or that it does not after all.</summary>
internal sealed record DuplicateDecision(bool Duplicate, string Remark);

/// <summary>The installations a person sees, and the flags of the team (spec LPT §6.2, §8).</summary>
internal sealed class SiteService(PortalDbContext db, TimeProvider time)
{
    private const int PageSize = 100;

    public async Task<IReadOnlyList<InstallationView>> InstallationsAsync(Actor actor, string? after, CancellationToken ct) => await (
        from installation in db.Installations
        join customer in db.OrganisationsOf(actor) on installation.CustomerId equals customer.Id
        where after == null || EF.Functions.Collate(installation.Id, "C").CompareTo(after) > 0
        orderby EF.Functions.Collate(installation.Id, "C")
        select new InstallationView(
            installation.Id, installation.Name, installation.Country, customer.Id, customer.Name, installation.FirstSeenAt, installation.LastCheckInAt, installation.DuplicateSince != null,
            actor.IsStaff ? db.Flags.Count(f => f.InstallationId == installation.Id && f.ClosedAt == null) : null)).Take(PageSize).ToListAsync(ct);

    /// <summary>The flags that wait for a person, the oldest first.</summary>
    public async Task<IReadOnlyList<FlagView>> FlagsAsync(CancellationToken ct) => [.. (await (
        from flag in db.Flags
        join installation in db.Installations on flag.InstallationId equals installation.Id
        join customer in db.Organisations on installation.CustomerId equals customer.Id
        where flag.ClosedAt == null
        orderby flag.RaisedAt, flag.Id
        select new { Flag = flag, SiteName = installation.Name, CustomerName = customer.Name }).Take(PageSize).ToListAsync(ct))
        .Select(f => new FlagView(f.Flag.Id, f.Flag.InstallationId, f.SiteName, f.CustomerName, f.Flag.Kind, JsonDocument.Parse(f.Flag.Details).RootElement, f.Flag.RaisedAt))];

    /// <summary>Closes a flag that a person looked at. The remark is kept with it.</summary>
    public async Task<Outcome<None>> CloseFlagAsync(Actor actor, Guid id, FlagClosing closing, CancellationToken ct)
    {
        if (!IsRemark(closing.Remark))
        {
            return Problems.Invalid;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = time.GetUtcNow();
        if (await db.Flags.Where(f => f.Id == id && f.ClosedAt == null).ExecuteUpdateAsync(
            f => f.SetProperty(x => x.ClosedAt, now).SetProperty(x => x.ClosedBy, actor.UserId).SetProperty(x => x.Remark, closing.Remark), ct) == 0)
        {
            return await db.Flags.AnyAsync(f => f.Id == id, ct) ? Problems.Conflict : Problems.NotFound;
        }

        db.Record(now, actor.UserId, "flag.closed", id);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return default(None);
    }

    public async Task<Outcome<None>> SetDuplicateAsync(Actor actor, string id, DuplicateDecision decision, CancellationToken ct)
    {
        if (!IsRemark(decision.Remark))
        {
            return Problems.Invalid;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = time.GetUtcNow();
        if (await db.Installations.Where(i => i.Id == id).ExecuteUpdateAsync(i => i.SetProperty(x => x.DuplicateSince, x => decision.Duplicate ? x.DuplicateSince ?? now : null), ct) == 0)
        {
            return Problems.NotFound;
        }

        var customer = await db.Installations.Where(i => i.Id == id).Select(i => i.CustomerId).SingleAsync(ct);
        db.Record(now, actor.UserId, decision.Duplicate ? "installation.duplicate" : "installation.notDuplicate", null, customer, new { installation = id, decision.Remark });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return default(None);
    }

    private static bool IsRemark(string text) => !string.IsNullOrWhiteSpace(text) && text.Length <= 500 && !text.Any(char.IsControl);
}
