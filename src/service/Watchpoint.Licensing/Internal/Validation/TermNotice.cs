using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>When the end of a licence is announced on the screens, and to whom (spec LIC §10). All of it in the time of the licence.</summary>
internal static class TermNotice
{
    /// <summary>From when the end of a term is announced to who manages the licence.</summary>
    public static readonly TimeSpan Term = TimeSpan.FromDays(30);

    /// <summary>From when everybody is told, and from when a trial or demo is announced at all.</summary>
    public static readonly TimeSpan LastWeek = TimeSpan.FromDays(7);

    /// <summary>The issue that announces an end, or <see langword="null"/> when it is too far away or over.</summary>
    public static LicenceIssueKind? Of(LicenceModelKind model, DateTimeOffset end, DateTimeOffset now)
    {
        var (kind, from) = model is LicenceModelKind.Trial or LicenceModelKind.Demo ? (LicenceIssueKind.TrialEnding, LastWeek) : (LicenceIssueKind.TermEnding, Term);
        return now <= end && end - now <= from ? kind : null;
    }

    /// <summary>Whether everybody who is signed in is told, and not only who manages the licence.</summary>
    public static bool ForEverybody(LicenceStatus status) => status.Licence?.ValidUntil is not { } end || end - status.EvaluatedAt <= LastWeek;

    /// <summary>What the screens say of the end: another date, or another circle of people, is news although the issues are the same.</summary>
    public static (DateTimeOffset? End, bool Everybody) Said(LicenceStatus status) =>
        status.Issues.Any(i => i.Kind is LicenceIssueKind.TermEnding or LicenceIssueKind.TrialEnding) ? (status.Licence?.ValidUntil, ForEverybody(status)) : default;
}
