using System.Globalization;
using Shouldly;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Notices;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Notices;

public sealed class LicenceDueTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private static LicenceStatus Status(LicenceState state, LicenceModelKind model = LicenceModelKind.Subscription, DateTimeOffset? until = null, params LicenceIssue[] issues) =>
        new(state, issues, new LicenceSummary("L-1", 1, "standard", model, until, []), new Usage(0, 0, 0, 0, 1, 0, new HashSet<string>(), _now), _now);

    private static LicenceIssue Issue(LicenceIssueKind kind, double sinceDays, double? graceDays) =>
        new(kind, _now.AddDays(sinceDays), graceDays is { } g ? _now.AddDays(g) : null, new Dictionary<string, object?>());

    // Asked every hour, each notice is told the first time that its id is seen.
    private static List<(double Day, LicenceNotice Notice)> Told(Func<DateTimeOffset, LicenceStatus> status, int days)
    {
        var seen = new HashSet<Guid>();
        return [.. from hour in Enumerable.Range(0, (days * 24) + 1)
                   let at = _now.AddHours(hour)
                   from notice in LicenceDue.Of(status(at), at)
                   where seen.Add(notice.Id)
                   select (hour / 24d, notice)];
    }

    [Theory]
    [InlineData(LicenceModelKind.Subscription, "10 33 39")]
    [InlineData(LicenceModelKind.Trial, "33 39")]
    public void LIC_U_147_The_end_of_a_term_is_told_30_7_and_1_days_before_that_of_a_trial_7_and_1(LicenceModelKind model, string days)
    {
        var end = _now.AddDays(40);
        var told = Told(_ => Status(LicenceState.Licensed, model, end), 45);

        string.Join(' ', told.Select(t => t.Day.ToString(CultureInfo.InvariantCulture))).ShouldBe(days);
        told.ShouldAllBe(t => t.Notice.Until == end && t.Notice.Kind == (model == LicenceModelKind.Trial ? LicenceNoticeKind.TrialEnding : LicenceNoticeKind.Ending));
        Told(_ => Status(LicenceState.Licensed, LicenceModelKind.Perpetual), 45).ShouldBeEmpty();
    }

    [Fact]
    public void LIC_U_148_A_grace_period_is_told_at_its_start_daily_in_its_last_week_and_when_the_site_is_restricted()
    {
        LicenceStatus At(DateTimeOffset at) => Status(at < _now.AddDays(14) ? LicenceState.Grace : LicenceState.Restricted, issues: Issue(LicenceIssueKind.FootprintMismatch, 0, 14));
        var told = Told(At, 30);

        told.Select(t => t.Day).ShouldBe([0, 7, 8, 9, 10, 11, 12, 13, 14]);
        told.SkipLast(1).ShouldAllBe(t => t.Notice.Kind == LicenceNoticeKind.Grace && t.Notice.Until == _now.AddDays(14));
        told[^1].Notice.Kind.ShouldBe(LicenceNoticeKind.Restricted);

        // An ended term: daily from the first day (LIC §10).
        Told(_ => Status(LicenceState.Grace, issues: Issue(LicenceIssueKind.TermExpired, 0, 14)), 13).Count.ShouldBe(14);

        // No grace, nothing to tell; a state that is not known, or no longer restricted, neither.
        Told(_ => Status(LicenceState.Licensed, issues: [Issue(LicenceIssueKind.SupportExpired, 0, null), Issue(LicenceIssueKind.QuotaExceeded, 0, null)]), 3).ShouldBeEmpty();
        Told(_ => Status(LicenceState.Unknown, until: _now.AddDays(3)), 1).ShouldBeEmpty();
        Told(_ => Status(LicenceState.Grace, issues: Issue(LicenceIssueKind.TermExpired, -20, -1)), 3).ShouldBeEmpty();
        Told(_ => Status(LicenceState.Unlicensed, issues: Issue(LicenceIssueKind.Missing, -1, null)), 3).ShouldHaveSingleItem().Notice.Problem.ShouldBe(LicenceIssueKind.Missing);
    }

    [Fact]
    public void LIC_U_214_A_copy_of_the_licence_is_told_when_it_is_found()
    {
        var told = Told(at => Status(LicenceState.Licensed, LicenceModelKind.Perpetual, issues: new LicenceIssue(LicenceIssueKind.LicenceCopied,
            at < _now.AddDays(5) ? _now : _now.AddDays(5), null, new Dictionary<string, object?>())), 8);

        told.Select(t => (t.Day, t.Notice.Kind)).ShouldBe([(0, LicenceNoticeKind.Copied), (5, LicenceNoticeKind.Copied)]);
    }

    [Theory]
    [InlineData(LicenceIssueKind.TemporaryOveruse, 30)]
    [InlineData(LicenceIssueKind.TermExpired, 30)]
    [InlineData(LicenceIssueKind.Tampered, 7)]
    public void LIC_U_152_An_issue_that_comes_and_goes_is_told_once_a_day_at_most_on_all_nodes_together(LicenceIssueKind kind, int graceDays)
    {
        // It begins again every three hours, and the second node sees it seven seconds later.
        LicenceStatus On(DateTimeOffset at, int late)
        {
            var since = _now.AddHours(Math.Floor((at - _now).TotalHours / 3) * 3).AddSeconds(late);
            return Status(LicenceState.Grace, issues: new LicenceIssue(kind, since, since.AddDays(graceDays), new Dictionary<string, object?>()));
        }

        var ids = Enumerable.Range(0, 5 * 24).Select(h => _now.AddHours(h).AddMinutes(1))
            .SelectMany(at => LicenceDue.Of(On(at, 0), at).Concat(LicenceDue.Of(On(at, 7), at)), (at, notice) => notice.Id);

        // 1 December 08:00 to 6 December 08:00: six dates.
        ids.Distinct().Count().ShouldBe(6);

        // The same for the restriction: the second node reaches it seven seconds later.
        var end = _now.AddHours(1);
        LicenceNotice Over(int late) => LicenceDue.Of(Status(LicenceState.Restricted, issues: new LicenceIssue(kind, end.AddDays(-graceDays), end.AddSeconds(late), new Dictionary<string, object?>())), end.AddMinutes(1)).ShouldHaveSingleItem();
        Over(7).ShouldBe(Over(0));
    }
}
