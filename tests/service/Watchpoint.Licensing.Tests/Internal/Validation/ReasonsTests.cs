using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Kernel.Testing;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Notices;
using Watchpoint.Licensing.Internal.Validation;
using Xunit;
using static Watchpoint.Licensing.Contracts.LicenceIssueKind;

namespace Watchpoint.Licensing.Tests.Internal.Validation;

/// <summary>Every reason of the restricted state (the table of spec LIC §10), with its own time of grace, from its begin to the way back.</summary>
public sealed class ReasonsTests
{
    private static readonly TimeSpan _day = TimeSpan.FromDays(1);
    private static readonly TimeSpan _moment = TimeSpan.FromSeconds(1);

    public static TheoryData<LicenceIssueKind> Kinds => [.. Reason.All.Select(r => r.Kind)];

    /// <summary>An older version does not find that the database holds another licence than the last one.</summary>
    public static TheoryData<LicenceIssueKind> KindsOfOlderVersions => [.. Reason.All.Select(r => r.Kind).Where(k => k != LicenceOutdated)];

    [Fact]
    public void LIC_U_062_Every_kind_with_a_time_of_grace_is_in_the_table_of_these_tests()
    {
        // The others have none: they restrict at once (Missing) or never. StateUnknown cannot be told by an evaluation: UnknownStateTests.
        Enum.GetValues<LicenceIssueKind>().Except(Reason.All.Select(r => r.Kind))
            .ShouldBe([QuotaExceeded, SupportExpired, Missing, FeatureMissing, TrialEnding, ClockRollback, ClockAhead, StateUnknown, CountsDiffer, LicenceCopied, TermEnding, OtherInstallation, ClientAtTwoAddresses], ignoreOrder: true);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task LIC_U_063_A_reason_is_told_restricts_the_site_after_its_own_time_and_not_before_and_leaves_when_it_is_repaired(LicenceIssueKind kind)
    {
        var reason = Reason.Of(kind);
        var (site, node) = await LicensedSite.CreateAsync(reason);
        using var _ = site;

        // The second time, more than a week later, it begins anew, with its whole time.
        for (var round = 0; round < 2; round++)
        {
            await reason.BeginAsync(node);
            var start = site.Time.GetUtcNow();
            var told = new List<(int Day, LicenceNoticeKind Kind)>();
            var seen = new HashSet<Guid>();
            for (var quarter = 0; quarter <= reason.Days * 4; quarter++)
            {
                site.Time.Advance(start + (quarter * _day / 4) - site.Time.GetUtcNow());
                var status = await node.EvaluateAsync();
                (status.State, node.Guard.Closed).ShouldBe((LicenceState.Grace, false), $"after {quarter / 4d} of {reason.Days} days");
                var issue = status.Issues.ShouldHaveSingleItem();
                (issue.Kind, issue.Since, issue.GraceUntil).ShouldBe((kind, start, start.AddDays(reason.Days)));
                Tell(status, quarter / 4);
            }

            site.Time.Advance(_moment);
            for (var day = reason.Days; day < reason.Days + 40; day++)
            {
                var status = await node.EvaluateAsync();
                (status.State, node.Guard.Closed).ShouldBe((LicenceState.Restricted, true), $"on day {day}");
                Tell(status, day);
                site.Time.Advance(_day);
            }

            // At its start, daily in the last week (an ended term: every day), and when the site is restricted.
            var days = Enumerable.Range(0, reason.Days).Where(d => d == 0 || kind == TermExpired || reason.Days - d <= 7);
            told.ShouldBe([.. days.Select(d => (d, LicenceNoticeKind.Grace)), (reason.Days, LicenceNoticeKind.Restricted)]);

            await reason.RepairAsync(node);
            var after = await node.EvaluateAsync();
            (after.State, node.Guard.Closed).ShouldBe((LicenceState.Licensed, false));
            after.Issues.ShouldBeEmpty();
            site.Time.Advance(Findings.GoesOn + _moment);
            (await node.EvaluateAsync()).Issues.ShouldBeEmpty();

            void Tell(LicenceStatus status, int day) => told.AddRange(LicenceDue.Of(status, site.Time.GetUtcNow())
                .Where(n => n.Problem == kind && seen.Add(n.Id)).Select(n => (day, n.Kind)));
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task LIC_U_064_A_restart_neither_shortens_nor_prolongs_the_time_and_does_not_lift_the_restriction(LicenceIssueKind kind)
    {
        var reason = Reason.Of(kind);
        var (site, node) = await LicensedSite.CreateAsync(reason);
        using var _ = site;
        await reason.BeginAsync(node);
        var begun = (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem();

        site.Time.Advance(reason.Days * _day / 2);
        node.Restart();
        var again = await node.EvaluateAsync();
        again.State.ShouldBe(LicenceState.Grace);
        (again.Issues.ShouldHaveSingleItem().Since, again.Issues[0].GraceUntil).ShouldBe((begun.Since, begun.GraceUntil));

        site.Time.Advance(begun.GraceUntil!.Value - site.Time.GetUtcNow());
        node.Restart();
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Grace);
        site.Time.Advance(_moment);
        node.Restart();
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);
        node.Restart();
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);

        // Without the database the node goes on with what it last knew.
        node.Restart(new Away());
        await Should.ThrowAsync<InvalidOperationException>(node.EvaluateAsync);
        new LicenceGate(node.Validator, node.Clock).Status.State.ShouldBe(LicenceState.Restricted);
        node.Guard.Closed.ShouldBeTrue();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task LIC_U_065_Another_node_that_takes_over_goes_on_with_the_time_of_the_site_and_is_not_held_for_a_reason_of_the_first(LicenceIssueKind kind)
    {
        var reason = Reason.Of(kind);
        var (site, node) = await LicensedSite.CreateAsync(reason);
        using var _ = site;
        await reason.BeginAsync(node);
        var begun = (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem();
        site.Time.Advance(reason.Days * _day / 2);
        await node.EvaluateAsync();

        var other = await site.AddNodeAsync(1);
        var taken = await other.EvaluateAsync();
        if (reason.OfNode)
        {
            taken.Issues.ShouldBeEmpty();
        }
        else
        {
            (taken.State, taken.Issues.ShouldHaveSingleItem().Since, taken.Issues[0].GraceUntil).ShouldBe((LicenceState.Grace, begun.Since, begun.GraceUntil));
        }

        site.Time.Advance(begun.GraceUntil!.Value - site.Time.GetUtcNow() + _moment);
        (await other.EvaluateAsync()).State.ShouldBe(reason.OfNode ? LicenceState.Licensed : LicenceState.Restricted);

        // The first node comes back: what the other one evaluated has not closed what is wrong here.
        var back = await node.EvaluateAsync();
        (back.State, back.Issues.ShouldHaveSingleItem().Since).ShouldBe((LicenceState.Restricted, begun.Since));
    }

    [Theory]
    [InlineData(TemporaryOveruse, FootprintMismatch)]
    [InlineData(TemporaryOveruse, NodeNotLicensed)]
    [InlineData(TemporaryOveruse, Unverifiable)]
    [InlineData(TemporaryOveruse, Tampered)]
    [InlineData(TermExpired, FootprintMismatch)]
    [InlineData(TermExpired, Unverifiable)]
    [InlineData(TermExpired, NodeNotLicensed)]
    [InlineData(OnlineValidationOverdue, TemporaryOveruse)]
    public async Task LIC_U_066_Of_two_reasons_each_keeps_its_own_time_and_the_site_is_free_when_both_are_gone(LicenceIssueKind first, LicenceIssueKind second)
    {
        var (one, two) = (Reason.Of(first), Reason.Of(second));
        var (site, node) = await LicensedSite.CreateAsync(one, two);
        using var _ = site;
        await one.BeginAsync(node);
        var begun = site.Time.GetUtcNow();
        await node.EvaluateAsync();
        site.Time.Advance(2 * _day);
        await two.BeginAsync(node);
        var joined = site.Time.GetUtcNow();

        var both = await node.EvaluateAsync();
        both.State.ShouldBe(LicenceState.Grace);
        both.Issues.ToDictionary(i => i.Kind, i => i.GraceUntil).ShouldBe(new Dictionary<LicenceIssueKind, DateTimeOffset?>
        {
            [first] = begun.AddDays(one.Days),
            [second] = joined.AddDays(two.Days),
        }, ignoreOrder: true);

        // The one that ends first restricts, whatever time the other one has left.
        var (sooner, later, end, last) = begun.AddDays(one.Days) < joined.AddDays(two.Days)
            ? (one, two, begun.AddDays(one.Days), joined.AddDays(two.Days))
            : (two, one, joined.AddDays(two.Days), begun.AddDays(one.Days));
        site.Time.Advance(end - site.Time.GetUtcNow());
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Grace);
        site.Time.Advance(_moment);
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);

        // Repaired, the other one goes on with the time it had.
        await sooner.RepairAsync(node);
        var left = await node.EvaluateAsync();
        (left.State, left.Issues.ShouldHaveSingleItem().Kind, left.Issues[0].GraceUntil).ShouldBe((LicenceState.Grace, later.Kind, last));
        site.Time.Advance(last - site.Time.GetUtcNow() + _moment);
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);
        if (sooner.Online)
        {
            // It has checked in every day since.
            await site.CheckInAsync();
        }

        await later.RepairAsync(node);
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Licensed);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task LIC_U_068_A_clock_that_is_corrected_by_less_than_a_day_changes_no_time(LicenceIssueKind kind)
    {
        var reason = Reason.Of(kind);
        var (site, node) = await LicensedSite.CreateAsync(reason);
        using var _ = site;
        await reason.BeginAsync(node);
        var begun = (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem();
        site.Time.Advance(reason.Days * _day / 2);

        foreach (var hours in new[] { 11, 0, -11, 0 })
        {
            node.Clock.Ahead = TimeSpan.FromHours(hours);
            var status = await node.EvaluateAsync();
            status.State.ShouldBe(LicenceState.Grace);

            // The clock is told beside it while it is wrong, and has no time of its own.
            status.Issues.Where(i => i.Kind != kind).Select(i => (i.Kind, i.GraceUntil)).ShouldBe(hours switch { 11 => [(ClockAhead, null)], -11 => [(ClockRollback, null)], _ => [] });
            var issue = status.Issues.Single(i => i.Kind == kind);
            (issue.Kind, issue.Since, issue.GraceUntil).ShouldBe((kind, begun.Since, begun.GraceUntil));
        }

        site.Time.Advance(begun.GraceUntil!.Value - site.Time.GetUtcNow());
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Grace);
        site.Time.Advance(_moment);
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);
    }

    [Theory]
    [InlineData(TemporaryOveruse)]
    [InlineData(TermExpired)]
    [InlineData(FootprintMismatch)]
    [InlineData(NodeNotLicensed)]
    [InlineData(Unverifiable)]
    public async Task LIC_U_069_A_clock_that_was_days_ahead_is_told_and_takes_nothing_from_the_time_of_a_reason(LicenceIssueKind kind)
    {
        var reason = Reason.Of(kind);
        var (site, node) = await LicensedSite.CreateAsync(reason);
        using var _ = site;
        await reason.BeginAsync(node);
        var begun = (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem();

        await node.WrongClockAsync(10 * _day);
        var corrected = await node.EvaluateAsync();

        // The time of the licence is ten days later, and so is the end.
        corrected.State.ShouldBe(LicenceState.Grace);
        corrected.Issues.ToDictionary(i => i.Kind, i => i.GraceUntil).ShouldBe(new Dictionary<LicenceIssueKind, DateTimeOffset?>
        {
            [kind] = begun.GraceUntil!.Value + (10 * _day),
            [ClockRollback] = null,
        }, ignoreOrder: true);

        // So many days of running as without it.
        for (var day = 1; day < reason.Days - 1; day++)
        {
            site.Time.Advance(_day);
            (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Grace, $"on day {day + 1}");
        }

        site.Time.Advance(_day + TimeSpan.FromHours(1));
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task LIC_U_070_A_restricted_site_stays_restricted_whatever_its_clock_says_until_the_reason_is_repaired(LicenceIssueKind kind)
    {
        var reason = Reason.Of(kind);
        var (site, node) = await LicensedSite.CreateAsync(reason);
        using var _ = site;
        await reason.BeginAsync(node);
        var since = (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().Since;
        site.Time.Advance((reason.Days * _day) + _moment);
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);

        var told = new HashSet<(Guid Id, LicenceNoticeKind Kind)>();
        foreach (var behind in new[] { TimeSpan.FromHours(23), 20 * _day, 200 * _day, TimeSpan.Zero })
        {
            node.Clock.Ahead = -behind;
            foreach (var restart in new[] { false, true })
            {
                if (restart)
                {
                    node.Restart();
                }

                var status = await node.EvaluateAsync();
                (status.State, node.Guard.Closed).ShouldBe((LicenceState.Restricted, true), $"{behind} behind");
                status.Issues.Single(i => i.Kind == kind).ShouldSatisfyAllConditions(i => i.Ended.ShouldBeTrue(), i => i.Since.ShouldBe(since));
                // Told once as the end of its time, and not as a time that is still running.
                told.UnionWith(LicenceDue.Of(status, node.Clock.GetUtcNow()).Where(n => n.Problem == kind).Select(n => (n.Id, n.Kind)));
            }
        }

        told.ShouldHaveSingleItem().Kind.ShouldBe(LicenceNoticeKind.Restricted);
        await reason.RepairAsync(node);
        var after = await node.EvaluateAsync();
        (after.State, after.Issues.Count).ShouldBe((LicenceState.Licensed, 0));
    }

    [Theory]
    [InlineData(TemporaryOveruse, true)]
    [InlineData(TermExpired, false)]
    [InlineData(OnlineValidationOverdue, false)]
    [InlineData(NodeNotLicensed, true)]
    public async Task LIC_U_161_A_newly_issued_licence_ends_the_restriction_and_the_same_one_again_does_not(LicenceIssueKind kind, bool stillThere)
    {
        var reason = Reason.Of(kind);
        var (site, node) = await LicensedSite.CreateAsync(reason);
        using var _ = site;
        await reason.BeginAsync(node);
        await node.EvaluateAsync();
        site.Time.Advance((reason.Days * _day) + _moment);
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);

        var importing = kind == NodeNotLicensed ? site.Nodes[1] : node;
        foreach (var damaged in new[] { false, true })
        {
            if (damaged)
            {
                // Also when the stored one can no longer be read: it is the same licence.
                await site.ReplaceInLicenceAsync("watchpoint-licence/1", "");
            }

            // One whose term is over is refused altogether.
            (await importing.ImportAsync(site.Licence)).IsSuccess.ShouldBe(kind != TermExpired);
            (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);
        }

        await importing.RenewAsync();
        var renewed = await node.EvaluateAsync();

        // What is still wrong begins anew, with its whole time.
        renewed.State.ShouldBe(stillThere ? LicenceState.Grace : LicenceState.Licensed);
        renewed.Issues.Select(i => (i.Kind, i.Since, i.Ended)).ShouldBe(stillThere ? [(kind, site.Time.GetUtcNow(), false)] : []);
    }

    [Fact]
    public async Task LIC_U_166_A_licence_that_is_new_to_the_site_ends_the_restriction_whenever_the_reason_began()
    {
        var reason = Reason.Of(TemporaryOveruse);
        var (site, node) = await LicensedSite.CreateAsync(reason);
        using var _ = site;
        site.Time.Advance(_day);
        var kept = site.NextLicence();
        site.Time.Advance(_day);
        await reason.BeginAsync(node);
        await node.EvaluateAsync();
        site.Time.Advance((reason.Days * _day) + _moment);
        await node.EvaluateAsync();

        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);

        (await node.ImportAsync(kept)).ShouldBeSuccess();

        // The use is still above the limit: a new time of grace.
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Grace);
    }

    [Fact]
    public async Task LIC_U_162_A_newly_issued_licence_helps_a_site_whose_clock_is_still_behind()
    {
        var (site, node) = await LicensedSite.CreateAsync(Reason.Of(TermExpired));
        using var _ = site;
        await Reason.Of(TermExpired).BeginAsync(node);
        await node.EvaluateAsync();
        site.Time.Advance((30 * _day) + _moment);
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);

        node.Clock.Ahead = -400 * _day;
        await node.RenewAsync();

        var status = await node.EvaluateAsync();
        status.State.ShouldBe(LicenceState.Licensed);
        status.Issues.ShouldHaveSingleItem().Kind.ShouldBe(ClockRollback);
    }

    [Theory]
    [InlineData(TemporaryOveruse)]
    [InlineData(TermExpired)]
    [InlineData(OnlineValidationOverdue)]
    public async Task LIC_U_163_What_was_found_while_the_clock_was_ahead_has_no_longer_time_than_any_other(LicenceIssueKind kind)
    {
        var reason = Reason.Of(kind);
        var (site, node) = await LicensedSite.CreateAsync(reason);
        using var _ = site;
        node.Clock.Ahead = 400 * _day;
        await node.EvaluateAsync();
        site.Time.Advance(_day - _moment);
        await node.EvaluateAsync();
        await site.UseAsync(kind == TemporaryOveruse ? LicensedSite.Units + 1 : LicensedSite.Units);
        site.Time.Advance(_moment);
        (await node.EvaluateAsync()).Issues.Single(i => i.Kind == kind).Since.ShouldBe(site.Time.GetUtcNow() + (400 * _day));
        if (reason.Online)
        {
            await site.CheckInAsync();
        }

        node.Clock.Ahead = TimeSpan.Zero;
        site.Time.Advance(_day);
        await node.RenewAsync();

        var status = await node.EvaluateAsync();
        status.Issues.ShouldAllBe(i => i.Since <= site.Time.GetUtcNow());
        status.Issues.Select(i => i.Kind).ShouldBe(kind == TemporaryOveruse ? [kind] : []);

        // The days of the check-in are counted from now as well.
        site.Time.Advance(23 * _day);
        (await node.EvaluateAsync()).Issues.Any(i => i.Kind == OnlineValidationOverdue).ShouldBe(reason.Online);
    }

    [Fact]
    public async Task LIC_U_164_A_site_that_was_off_for_months_has_two_weeks_to_check_in()
    {
        var (site, node) = await LicensedSite.CreateAsync(Reason.Of(OnlineValidationOverdue));
        using var _ = site;
        site.Time.Advance(120 * _day);
        node.Restart();

        var status = await node.EvaluateAsync();

        status.State.ShouldBe(LicenceState.Grace);
        status.Issues.ShouldHaveSingleItem().GraceUntil.ShouldBe(site.Time.GetUtcNow() + (14 * _day));
        site.Time.Advance((14 * _day) + _moment);
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);

        // Off again: no more time.
        site.Time.Advance(120 * _day);
        node.Restart();
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);
        await site.CheckInAsync();
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Licensed);
    }

    [Theory]
    [MemberData(nameof(KindsOfOlderVersions))]
    public async Task LIC_U_165_A_site_that_was_restricted_before_the_update_stays_so(LicenceIssueKind kind)
    {
        var reason = Reason.Of(kind);
        var (site, node) = await LicensedSite.CreateAsync(reason);
        using var _ = site;
        await reason.BeginAsync(node);
        await node.EvaluateAsync();
        site.Time.Advance((reason.Days * _day) + _moment);
        await node.EvaluateAsync();

        // An older version knows neither when the time ended nor when a licence was issued.
        await site.GoBackToOldVersionAsync(knowsEnd: false);
        await using (var db = site.Database.CreateDbContext())
        {
            await db.Licences.ExecuteUpdateAsync(l => l.SetProperty(x => x.IssuedAt, (DateTimeOffset?)null), TestContext.Current.CancellationToken);
        }

        node.Restart();
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);
        node.Clock.Ahead = -20 * _day;
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);
    }

    public static MatrixTheoryData<LicenceIssueKind, LicenceIssueKind> WhileUnread { get; } =
        new MatrixTheoryData<LicenceIssueKind, LicenceIssueKind>([TemporaryOveruse, TermExpired, OnlineValidationOverdue, FootprintMismatch, NodeNotLicensed], [Unverifiable, Tampered]);

    [Theory]
    [MemberData(nameof(WhileUnread))]
    public async Task LIC_U_154_A_restricted_site_stays_so_while_its_licence_cannot_be_read(LicenceIssueKind first, LicenceIssueKind unread)
    {
        var reason = Reason.Of(first);
        var (site, node) = await LicensedSite.CreateAsync(reason);
        using var _ = site;
        await reason.BeginAsync(node);
        var since = (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().Since;
        site.Time.Advance((reason.Days * _day) + _moment);
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);

        await Reason.Of(unread).BeginAsync(node);
        foreach (var restart in new[] { false, true })
        {
            if (restart)
            {
                node.Restart();
            }

            var status = await node.EvaluateAsync();
            status.State.ShouldBe(LicenceState.Restricted);
            status.Issues.Single(i => i.Kind == first).ShouldSatisfyAllConditions(i => i.Since.ShouldBe(since), i => i.GraceUntil.ShouldBe(since.AddDays(reason.Days)));
        }

        // Read again and nothing repaired: the same finding, not a new one.
        if (unread == Unverifiable)
        {
            await Reason.Of(unread).RepairAsync(node);
            var read = await node.EvaluateAsync();
            (read.State, read.Issues.ShouldHaveSingleItem().Since).ShouldBe((LicenceState.Restricted, since));
        }
    }

    [Fact]
    public async Task LIC_U_155_A_licence_that_becomes_unreadable_in_another_way_starts_no_second_time_of_grace()
    {
        var unverifiable = Reason.Of(Unverifiable);
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        await unverifiable.BeginAsync(node);
        await node.EvaluateAsync();
        site.Time.Advance((unverifiable.Days * _day) + _moment);
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);

        await Reason.Of(Tampered).BeginAsync(node);
        var status = await node.EvaluateAsync();

        status.State.ShouldBe(LicenceState.Restricted);
        status.Issues.Select(i => i.Kind).ShouldBe([Tampered, Unverifiable], ignoreOrder: true);
    }
}
