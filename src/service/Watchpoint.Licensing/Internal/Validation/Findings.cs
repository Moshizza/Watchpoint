using Watchpoint.Licensing.Contracts;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>What is wrong with the licence and since when (spec LIC §10): a time of grace starts once, whichever node evaluates.</summary>
internal static class Findings
{
    private const string Site = "";

    /// <summary>The time of grace of each kind that has one.</summary>
    public static readonly IReadOnlyDictionary<LicenceIssueKind, TimeSpan> Grace = new Dictionary<LicenceIssueKind, TimeSpan>
    {
        [LicenceIssueKind.TemporaryOveruse] = TimeSpan.FromDays(30),
        [LicenceIssueKind.TermExpired] = TimeSpan.FromDays(30),
        [LicenceIssueKind.OnlineValidationOverdue] = TimeSpan.FromDays(7),
        [LicenceIssueKind.FootprintMismatch] = TimeSpan.FromDays(14),
        [LicenceIssueKind.NodeNotLicensed] = TimeSpan.FromDays(14),
        [LicenceIssueKind.Tampered] = TimeSpan.FromDays(3),
        [LicenceIssueKind.Unverifiable] = TimeSpan.FromDays(14),
        [LicenceIssueKind.RecordsLost] = TimeSpan.FromDays(14),
    };

    /// <summary>The findings that concern a node: those of the site and its own.</summary>
    public static Dictionary<LicenceIssueKind, KeptFinding> Open(SiteRecord record, string node) => record.Findings.Where(f => f.Node == Site || f.Node == node)
        .Where(f => Enum.TryParse<LicenceIssueKind>(f.Kind, out _)).ToDictionary(f => Enum.Parse<LicenceIssueKind>(f.Kind));

    /// <summary>
    /// Opens what is raised for the first time, marks what has ended and closes what is no longer raised. What only a licence closes stays
    /// (<see cref="SiteRecord.OnlyByLicence"/>), and so does a kind that only a newer version knows.
    /// </summary>
    public static SiteRecord Reconcile(SiteRecord record, string node, IReadOnlyList<LicenceIssue> raised)
    {
        var open = Open(record, node);
        var mine = open.Values.ToHashSet(ReferenceEqualityComparer.Instance);
        var next = record.Findings.Where(f => !mine.Contains(f) || (SiteRecord.OnlyByLicence(f.Kind) && raised.All(i => i.Kind.ToString() != f.Kind))).ToList();
        foreach (var issue in raised.DistinctBy(i => i.Kind))
        {
            var known = open.GetValueOrDefault(issue.Kind)
                ?? new KeptFinding(issue.Kind.ToString(), OfNode(issue.Kind) ? node : Site, issue.Since, issue.GraceUntil, null);

            // The time was fixed when the finding was opened; a row of an older version has none. A kind that has none any more restricts nothing.
            var until = issue.GraceUntil is null ? null : known.GraceUntil ?? known.Since + (issue.GraceUntil - issue.Since);
            next.Add(known with { GraceUntil = until, EndedAt = until is null ? null : known.EndedAt ?? (record.Time > until ? record.Time : null) });
        }

        return record with { Findings = next };
    }

    private static bool OfNode(LicenceIssueKind kind) => kind is LicenceIssueKind.FootprintMismatch or LicenceIssueKind.ClockRollback or LicenceIssueKind.ClockAhead
        or LicenceIssueKind.NodeNotLicensed;
}
