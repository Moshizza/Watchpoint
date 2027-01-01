using System.Globalization;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;

namespace Watchpoint.Licensing.Internal.Notices;

/// <summary>Something the chosen people are to be told now.</summary>
/// <param name="Cause">What it is about; the same through all its steps.</param>
/// <param name="Step">The step, unique in its cause.</param>
/// <param name="Since">When this step began: who was told something about the cause since then was told of it.</param>
/// <param name="Notice">The id that the notice of this step to those who manage the licence has, if there is one.</param>
/// <param name="Kind">What is said.</param>
/// <param name="Problem">The problem.</param>
/// <param name="Until">The date it is about.</param>
internal sealed record WarningDue(string Cause, string Step, DateTimeOffset Since, Guid Notice, LicenceNoticeKind Kind, LicenceIssueKind? Problem, DateTimeOffset? Until)
{
    private static readonly TimeSpan _day = TimeSpan.FromDays(1);

    /// <summary>Everything that can be told, whatever the site has chosen: for the question whether a cause still holds.</summary>
    public static readonly LicenceWarningSettings Everything = LicenceWarningSettings.Default with { DaysBefore = [LicenceWarningSettings.MaxDaysBefore, TrialSteps] };

    /// <summary>A trial lasts 30 days: thirty days before its end there is nothing to say yet.</summary>
    private const int TrialSteps = 29;

    /// <summary>
    /// What is due for the chosen people (spec LIC §10). A pure function as <see cref="LicenceDue"/>, with the steps the site chose, and always the present step only:
    /// what fell into the time in which the service was off is not made up for.
    /// </summary>
    public static IEnumerable<WarningDue> Of(LicenceStatus status, DateTimeOffset now, LicenceWarningSettings settings)
    {
        if (status.State == LicenceState.Unknown)
        {
            yield break;
        }

        if (settings.Tell.Term && status.Licence is { ValidUntil: { } end } licence && end > now)
        {
            var trial = licence.ModelKind is LicenceModelKind.Trial or LicenceModelKind.Demo;
            var step = settings.DaysBefore.Where(d => end - now <= d * _day && (!trial || d <= TrialSteps)).DefaultIfEmpty(0).Min();
            if (step > 0)
            {
                var cause = LicenceDue.EndOf(licence.LicenceId, end);
                yield return new WarningDue(cause, Number(step), end - (step * _day), LicenceDue.IdOf($"{cause}|{Number(step)}"),
                    trial ? LicenceNoticeKind.TrialEnding : LicenceNoticeKind.Ending, null, end);
            }
        }

        foreach (var issue in status.Issues.Where(i => i.Kind != LicenceIssueKind.LicenceCopied))
        {
            if (LicenceDue.IsOver(issue, now))
            {
                if (settings.Tell.Restriction && status.State is LicenceState.Restricted or LicenceState.Unlicensed)
                {
                    var date = LicenceDue.Date(issue.GraceUntil ?? issue.Since);
                    yield return new WarningDue($"{issue.Kind}|restricted", date, StartOf(issue.GraceUntil ?? issue.Since), LicenceDue.IdOf($"{issue.Kind}|{date}|restricted"),
                        LicenceNoticeKind.Restricted, issue.Kind, null);
                }
            }
            else if (issue.GraceUntil is { } until && (issue.Kind == LicenceIssueKind.OnlineValidationOverdue ? settings.Tell.CheckIn : settings.Tell.Grace))
            {
                // By the date and not by the exact start, as the notices: one that comes and goes is told once a day at most.
                var day = settings.DailyInGrace || until - now <= _day ? (int)Math.Max(0, Math.Floor((now - issue.Since) / _day)) : 0;
                var at = issue.Since.AddDays(day);
                yield return new WarningDue(issue.Kind.ToString(), LicenceDue.Date(at), StartOf(at), LicenceDue.IdOf($"{issue.Kind}|{LicenceDue.Date(at)}"), LicenceNoticeKind.Grace, issue.Kind, until);
            }
        }
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static DateTimeOffset StartOf(DateTimeOffset at) => new(at.UtcDateTime.Date, TimeSpan.Zero);
}
