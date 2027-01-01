using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;

namespace Watchpoint.Licensing.Internal.Notices;

/// <summary>
/// What is to be told about a licence state at a moment (spec LIC §10). A pure function: the ids say which notices are the same,
/// so asking every minute and on every node tells each once.
/// </summary>
internal static class LicenceDue
{
    private static readonly TimeSpan _day = TimeSpan.FromDays(1);
    private static readonly TimeSpan _lastWeek = TimeSpan.FromDays(7);

    public static IEnumerable<LicenceNotice> Of(LicenceStatus status, DateTimeOffset now)
    {
        if (status.State == LicenceState.Unknown)
        {
            yield break;
        }

        if (status.Licence is { ValidUntil: { } end } licence && end > now)
        {
            // A trial lasts 30 days: thirty days before its end there is nothing to say yet.
            var trial = licence.ModelKind is LicenceModelKind.Trial or LicenceModelKind.Demo;
            var left = end - now;
            var step = left <= _day ? 1 : left <= _lastWeek ? 7 : left <= TimeSpan.FromDays(30) && !trial ? 30 : 0;
            if (step > 0)
            {
                yield return new LicenceNotice(IdOf($"{EndOf(licence.LicenceId, end)}|{step}"), trial ? LicenceNoticeKind.TrialEnding : LicenceNoticeKind.Ending, Until: end);
            }
        }

        foreach (var issue in status.Issues)
        {
            if (issue.Kind == LicenceIssueKind.LicenceCopied)
            {
                yield return new LicenceNotice(IdOf($"{issue.Kind}|{Date(issue.Since)}"), LicenceNoticeKind.Copied);
                continue;
            }

            // One id per kind and date, whatever the exact start: an issue that comes and goes begins anew each time, and nodes see it
            // seconds apart. The restriction has an id of its own: another node's reminder of that day must not take its place.
            if (IsOver(issue, now))
            {
                // Only what restricts the site says so: a last known state may be older than the repair.
                if (status.State is LicenceState.Restricted or LicenceState.Unlicensed)
                {
                    yield return new LicenceNotice(IdOf($"{issue.Kind}|{Date(issue.GraceUntil ?? issue.Since)}|restricted"), LicenceNoticeKind.Restricted, issue.Kind);
                }
            }
            else if (issue.GraceUntil is { } until)
            {
                // When it starts, then every day once it is urgent; an ended term is, from the first day.
                var daily = issue.Kind == LicenceIssueKind.TermExpired || until - now <= _lastWeek;
                var day = daily ? (int)Math.Max(0, Math.Floor((now - issue.Since) / _day)) : 0;
                yield return new LicenceNotice(IdOf($"{issue.Kind}|{Date(issue.Since.AddDays(day))}"), LicenceNoticeKind.Grace, issue.Kind, until);
            }
        }
    }

    /// <summary>Whether an issue has no time of grace left.</summary>
    public static bool IsOver(LicenceIssue issue, DateTimeOffset now) => issue.Kind == LicenceIssueKind.Missing || issue.Ended || issue.GraceUntil <= now;

    /// <summary>The name of the end of a licence.</summary>
    public static string EndOf(string licence, DateTimeOffset end) => $"end|{licence}|{Second(end)}";

    public static Guid IdOf(string cause) => new(SHA256.HashData(Encoding.UTF8.GetBytes("licence|" + cause)).AsSpan(0, 16));

    public static string Date(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // The database keeps less of a time than the memory has.
    private static string Second(DateTimeOffset at) => at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
}
