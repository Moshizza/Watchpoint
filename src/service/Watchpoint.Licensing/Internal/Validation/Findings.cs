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
        [LicenceIssueKind.Tampered] = TimeSpan.FromDays(7),
        [LicenceIssueKind.Unverifiable] = TimeSpan.FromDays(14),
        [LicenceIssueKind.RecordsLost] = TimeSpan.FromDays(14),
        [LicenceIssueKind.LicenceOutdated] = TimeSpan.FromDays(14),
        [LicenceIssueKind.StateUnknown] = TimeSpan.FromDays(14),
    };

    /// <summary>A finding that comes back within this time goes on with the days it has left; those in between do not count.</summary>
    public static readonly TimeSpan GoesOn = TimeSpan.FromDays(7);

    /// <summary>What a finding has at least when it comes back for the first time.</summary>
    public static readonly TimeSpan AtLeast = TimeSpan.FromDays(1);

    /// <summary>The findings that concern a node: those of the site and its own. Of two of one kind the one that restricts first counts.</summary>
    public static Dictionary<LicenceIssueKind, KeptFinding> Open(SiteRecord record, string node) => record.Findings.Where(f => Concerns(f, node))
        .GroupBy(f => Enum.Parse<LicenceIssueKind>(f.Kind))
        .ToDictionary(g => g.Key, g => g.OrderBy(f => f.EndedAt is null).ThenBy(f => f.GraceUntil ?? DateTimeOffset.MaxValue).First());

    /// <summary>
    /// Opens what is raised for the first time, marks what has ended and closes what is no longer raised. What only a licence closes stays
    /// (<see cref="SiteRecord.OnlyByLicence"/>), and so does a kind that only a newer version knows.
    /// </summary>
    public static SiteRecord Reconcile(SiteRecord record, string node, IReadOnlyList<LicenceIssue> raised)
    {
        var open = Open(record, node);
        var next = record.Findings.Where(f => !Concerns(f, node) || (SiteRecord.OnlyByLicence(f.Kind) && raised.All(i => i.Kind.ToString() != f.Kind))).ToList();
        var past = record.Past.Where(f => record.Time - f.ClosedAt <= GoesOn).ToList();
        foreach (var issue in raised.DistinctBy(i => i.Kind))
        {
            var of = Of(issue.Kind, node);
            var known = open.GetValueOrDefault(issue.Kind) ?? Again(issue.Kind) ?? new KeptFinding(issue.Kind.ToString(), of, issue.Since, issue.GraceUntil, null);
            known = known with { Quota = issue.Kind == LicenceIssueKind.TemporaryOveruse ? issue.Details.GetValueOrDefault("quota") as string : null };

            // The time was fixed when the finding was opened; a row of an older version has none. A kind that has none any more restricts nothing.
            var until = issue.GraceUntil is null ? null : known.GraceUntil ?? known.Since + (issue.GraceUntil - issue.Since);
            next.Add(known with { Node = of, GraceUntil = until, EndedAt = until is null ? null : known.EndedAt ?? (record.Time > until ? record.Time : null) });
        }

        past.AddRange(open.Where(o => o.Value.GraceUntil is not null && !SiteRecord.OnlyByLicence(o.Value.Kind) && raised.All(i => i.Kind != o.Key))
            .Select(o => new PastFinding(o.Value with { Node = Of(o.Key, node) }, record.Time)));
        return record with { Findings = next, Past = past };

        KeptFinding? Again(LicenceIssueKind kind)
        {
            // An overuse of an older version may have been about seats or mobile users, which restrict nothing any more: a new one does not go on with its days. It is
            // kept all the same, so that a node of that version goes on with it during the update and tells nobody twice.
            if (past.Find(p => p.Finding.Kind == kind.ToString() && p.Finding.Node == Of(kind, node) && (kind != LicenceIssueKind.TemporaryOveruse || p.Finding.Quota is not null)) is not { } before)
            {
                return null;
            }

            past.Remove(before);
            var left = before.Finding.GraceUntil + (record.Time - before.ClosedAt);
            var extend = !before.Finding.Extended && left < record.Time + AtLeast;
            return before.Finding with { GraceUntil = extend ? record.Time + AtLeast : left, EndedAt = null, Extended = extend || before.Finding.Extended };
        }
    }

    private static bool Concerns(KeptFinding f, string node) => (f.Node == Site || f.Node == node) && Enum.TryParse<LicenceIssueKind>(f.Kind, out _);

    private static string Of(LicenceIssueKind kind, string node) => OfNode(kind) ? node : Site;

    /// <summary>Whether an issue is about one node: the others do not see it.</summary>
    public static bool OfNode(LicenceIssueKind kind) => kind is LicenceIssueKind.FootprintMismatch or LicenceIssueKind.ClockRollback or LicenceIssueKind.ClockAhead
        or LicenceIssueKind.NodeNotLicensed or LicenceIssueKind.CountsDiffer or LicenceIssueKind.LicenceCopied or LicenceIssueKind.ClientAtTwoAddresses;
}
