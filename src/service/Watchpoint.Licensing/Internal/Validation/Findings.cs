using Microsoft.EntityFrameworkCore;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Storage;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>
/// The open findings (spec LIC §10): what was found and since when, so that a grace period starts once, whatever node
/// evaluates and however often it restarts. A finding about one node's hardware or clock belongs to that node. One whose time has ended is marked:
/// it restricts until it is closed, whatever the clock says then.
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
    /// <param name="dbFactory">Factory for the licensing database context.</param>
    /// <param name="node">This node.</param>
    /// <param name="raised">What is wrong now.</param>
    /// <param name="now">The time of the licence.</param>
    /// <param name="pause">How long this node and the whole site did not run since the last evaluation: a time of grace is a time of running.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="beforeStore">Called before the write, for tests of what another node does meanwhile.</param>
    /// <returns>Of each open finding, as stored: since when it is open, until when its time of grace lasts, and whether that has ended.</returns>
    public static async Task<Dictionary<LicenceIssueKind, (DateTimeOffset Since, DateTimeOffset? GraceUntil, bool Ended)>> ReconcileAsync(IDbContextFactory<LicensingDbContext> dbFactory, string node,
        IReadOnlyList<LicenceIssue> raised, DateTimeOffset now, (TimeSpan Node, TimeSpan Site) pause, CancellationToken ct, Func<Task>? beforeStore = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var open = await OpenAsync(db, node, ct).ConfigureAwait(false);
            var found = new Dictionary<LicenceIssueKind, (DateTimeOffset Since, DateTimeOffset? GraceUntil, bool Ended)>();
            foreach (var issue in raised.DistinctBy(i => i.Kind))
            {
                if (open.TryGetValue(issue.Kind, out var known))
                {
                    // The time was fixed when the finding was opened; a row of an older version has none.
                    // A kind that has none any more restricts nothing, whatever an older version wrote.
                    var until = issue.GraceUntil is null ? null : known.GraceUntil ?? known.Since + (issue.GraceUntil - issue.Since);
                    var paused = known.Node == Site ? pause.Site : pause.Node;
                    if (known.EndedAt is null && until is not null && paused > TimeSpan.Zero)
                    {
                        known.GraceUntil = until += paused;
                    }

                    if (known.EndedAt is null && now > until)
                    {
                        known.EndedAt = now;
                    }

                    found[issue.Kind] = (known.Since, until, until is not null && known.EndedAt is not null);
                    continue;
                }

                found[issue.Kind] = (issue.Since, issue.GraceUntil, false);
                db.Findings.Add(new LicenceFindingRecord
                {
                    Id = Guid.CreateVersion7(),
                    Kind = issue.Kind.ToString(),
                    Node = issue.Kind is LicenceIssueKind.FootprintMismatch or LicenceIssueKind.ClockRollback or LicenceIssueKind.ClockAhead or LicenceIssueKind.NodeNotLicensed ? node : Site,
                    Since = issue.Since,
                    GraceUntil = issue.GraceUntil,
                });
            }

            foreach (var (kind, finding) in open)
            {
                if (kind != LicenceIssueKind.Tampered && raised.All(i => i.Kind != kind))
                {
                    finding.ClearedAt = now;
                }
            }

            if (beforeStore is not null)
            {
                await beforeStore().ConfigureAwait(false);
            }

            try
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                return found;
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

    /// <summary>
    /// A newly issued licence closes what restricted the site when it was issued, on every node, and what was found while the clock was ahead. What is
    /// still wrong is found again with its whole time; what has time left keeps it.
    /// </summary>
    public static async Task ClearEndedAsync(LicensingDbContext db, DateTimeOffset issued, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var finding in (await db.Findings.AsTracking().Where(f => f.ClearedAt == null).ToListAsync(ct).ConfigureAwait(false))
            .Where(f => (f.EndedAt is not null && f.Since < issued) || (f.Since > now && issued <= now)))
        {
            finding.ClearedAt = now;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
