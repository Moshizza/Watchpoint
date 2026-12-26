using Microsoft.EntityFrameworkCore;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Storage;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>
/// The open findings (spec LIC §10): what was found and since when, so that a grace period starts once, whatever node
/// evaluates and however often it restarts. A finding about one node's hardware or clock belongs to that node.
/// </summary>
internal static class Findings
{
    private const string Site = "";

    /// <summary>The open findings of the site and of this node, by kind.</summary>
    public static async Task<Dictionary<LicenceIssueKind, LicenceFindingRecord>> OpenAsync(LicensingDbContext db, string node, CancellationToken ct)
    {
        var open = await db.Findings.AsTracking().Where(f => f.ClearedAt == null && (f.Node == Site || f.Node == node))
            .ToListAsync(ct).ConfigureAwait(false);
        var found = new Dictionary<LicenceIssueKind, LicenceFindingRecord>();
        foreach (var finding in open)
        {
            if (Enum.TryParse<LicenceIssueKind>(finding.Kind, out var kind))
            {
                found[kind] = finding;
            }
        }

        return found;
    }

    /// <summary>
    /// Opens what is raised for the first time and closes what is no longer raised. Tampering stays open until a valid
    /// import (<see cref="ClearTamperedAsync"/>): the next evaluation no longer sees the edit, which was written over.
    /// </summary>
    /// <returns>Since when each open finding is open, as stored.</returns>
    public static async Task<Dictionary<LicenceIssueKind, DateTimeOffset>> ReconcileAsync(IDbContextFactory<LicensingDbContext> dbFactory, string node,
        IReadOnlyList<LicenceIssue> raised, DateTimeOffset now, CancellationToken ct, Func<Task>? beforeStore = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var open = await OpenAsync(db, node, ct).ConfigureAwait(false);
            var since = open.ToDictionary(f => f.Key, f => f.Value.Since);
            foreach (var issue in raised.Where(i => !open.ContainsKey(i.Kind)).DistinctBy(i => i.Kind))
            {
                since[issue.Kind] = issue.Since;
                db.Findings.Add(new LicenceFindingRecord
                {
                    Id = Guid.CreateVersion7(),
                    Kind = issue.Kind.ToString(),
                    Node = issue.Kind is LicenceIssueKind.FootprintMismatch or LicenceIssueKind.ClockRollback or LicenceIssueKind.NodeNotLicensed ? node : Site,
                    Since = issue.Since,
                });
            }

            foreach (var (kind, finding) in open)
            {
                if (kind != LicenceIssueKind.Tampered && raised.All(i => i.Kind != kind))
                {
                    finding.ClearedAt = now;
                    since.Remove(kind);
                }
            }

            if (beforeStore is not null)
            {
                await beforeStore().ConfigureAwait(false);
            }

            try
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                return since;
            }
            catch (DbUpdateException ex) when (attempt == 1 && UniqueViolation.Is(ex))
            {
                // Another node opened the same finding at this moment: read it and go on with its start.
            }
        }
    }

    public static async Task ClearTamperedAsync(LicensingDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var tampered = nameof(LicenceIssueKind.Tampered);
        foreach (var finding in await db.Findings.AsTracking().Where(f => f.ClearedAt == null && f.Kind == tampered).ToListAsync(ct).ConfigureAwait(false))
        {
            finding.ClearedAt = now;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
