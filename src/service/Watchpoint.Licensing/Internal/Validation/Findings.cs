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
    public static void Reconcile(LicensingDbContext db, Dictionary<LicenceIssueKind, LicenceFindingRecord> open, IReadOnlyList<LicenceIssue> raised,
        string node, DateTimeOffset now)
    {
        foreach (var issue in raised.Where(i => !open.ContainsKey(i.Kind)).DistinctBy(i => i.Kind))
        {
            db.Findings.Add(new LicenceFindingRecord
            {
                Id = Guid.CreateVersion7(),
                Kind = issue.Kind.ToString(),
                Node = issue.Kind is LicenceIssueKind.FootprintMismatch or LicenceIssueKind.ClockRollback ? node : Site,
                Since = issue.Since,
            });
        }

        foreach (var (kind, finding) in open)
        {
            if (kind != LicenceIssueKind.Tampered && raised.All(i => i.Kind != kind))
            {
                finding.ClearedAt = now;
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
