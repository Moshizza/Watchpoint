using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Audit;
using Watchpoint.Portal.Issuance;
using Watchpoint.Portal.Push;
using Watchpoint.Portal.Storage;
using Watchpoint.Portal.Web;

namespace Watchpoint.Portal.Sites;

/// <summary><paramref name="Licence"/> is the newest one, also when it was taken back; <paramref name="OpenFlags"/> only for the staff; <paramref name="PushCode"/>: whether a code for the push relay can be had.</summary>
internal sealed record InstallationView(
    string Id, string Name, string? Country, Guid CustomerId, string CustomerName, DateTimeOffset FirstSeenAt, DateTimeOffset? LastCheckInAt, bool Duplicate, int? OpenFlags, SiteLicence? Licence = null, bool PushCode = false);

/// <summary><paramref name="Until"/>: the last day of the support of a perpetual licence, of the licence itself for the other models.</summary>
internal sealed record SiteLicence(string LicenceId, int Version, bool Revoked, string Edition, LicenceModelKind Model, DateOnly Until, LicenceQuotas Quotas);

internal sealed record FlagView(Guid Id, string InstallationId, string SiteName, string CustomerName, FlagKind Kind, JsonElement Reason, DateTimeOffset RaisedAt);

internal sealed record FlagClosing(string Remark);

/// <summary>A person's decision that an installation runs twice, or that it does not after all.</summary>
internal sealed record DuplicateDecision(bool Duplicate, string Remark);

/// <summary>The installations a person sees, and the flags of the team (spec LPT §6.2, §8).</summary>
internal sealed class SiteService(PortalDbContext db, PushKey push, TimeProvider time)
{
    private const int PageSize = 100;

    public Task<IReadOnlyList<InstallationView>> InstallationsAsync(Actor actor, string? after, CancellationToken ct) =>
        ReadAsync(actor, db.Installations.Where(i => after == null || EF.Functions.Collate(i.Id, "C").CompareTo(after) > 0), ct);

    public async Task<Outcome<InstallationView>> InstallationAsync(Actor actor, string id, CancellationToken ct) =>
        await ReadAsync(actor, db.Installations.Where(i => i.Id == id), ct) is [var installation] ? installation : Problems.NotFound;

    private async Task<IReadOnlyList<InstallationView>> ReadAsync(Actor actor, IQueryable<Installation> installations, CancellationToken ct)
    {
        var offered = push.IsSet;
        var read = await (
        from installation in installations
        join customer in db.OrganisationsOf(actor) on installation.CustomerId equals customer.Id
        orderby EF.Functions.Collate(installation.Id, "C")
        select new InstallationView(
            installation.Id, installation.Name, installation.Country, customer.Id, customer.Name, installation.FirstSeenAt, installation.LastCheckInAt, installation.DuplicateSince != null,
            actor.IsStaff ? db.Flags.Count(f => f.InstallationId == installation.Id && f.ClosedAt == null) : null, null,
            offered && db.NewestLicences().Any(l => l.InstallationId == installation.Id && l.RevokedAt == null))).Take(PageSize).ToListAsync(ct);
        var ids = read.ConvertAll(i => i.Id);
        var licences = (await (
            from licence in db.NewestLicences()
            join draft in db.LicenceDrafts on licence.RequestId equals draft.RequestId
            where ids.Contains(licence.InstallationId)
            select new { licence.InstallationId, Revoked = licence.RevokedAt != null, draft.Payload }).ToListAsync(ct)).ToDictionary(l => l.InstallationId);
        return read.ConvertAll(i => licences.GetValueOrDefault(i.Id) is { } licence && LicenceFile.ReadPayload(licence.Payload) is { } payload
            ? i with { Licence = new SiteLicence(payload.LicenceId, payload.Version, licence.Revoked, payload.Edition, payload.Model.Kind, DraftView.Until(payload.Model), payload.Quotas) }
            : i);
    }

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
