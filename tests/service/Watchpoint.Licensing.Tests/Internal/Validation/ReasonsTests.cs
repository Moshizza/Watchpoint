using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Notices;
using Watchpoint.Licensing.Internal.Storage;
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

    [Fact]
    public void LIC_U_062_Every_kind_with_a_time_of_grace_is_in_the_table_of_these_tests()
    {
        // The others have none: they restrict at once (Missing) or never.
        Enum.GetValues<LicenceIssueKind>().Except(Reason.All.Select(r => r.Kind))
            .ShouldBe([QuotaExceeded, SupportExpired, Missing, FeatureMissing, TrialEnding], ignoreOrder: true);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task LIC_U_063_A_reason_is_told_restricts_the_site_after_its_own_time_and_not_before_and_leaves_when_it_is_repaired(LicenceIssueKind kind)
    {
        var reason = Reason.Of(kind);
        var (site, node) = await LicensedSite.CreateAsync(reason);
        using var _ = site;

        // The second time it begins anew, with its whole time.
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

        // Without the database the node says what it last knew, and refuses nothing.
        node.Restart(new Away());
        await Should.ThrowAsync<InvalidOperationException>(node.EvaluateAsync);
        new LicenceGate(node.Validator, node.Clock).Status.State.ShouldBe(LicenceState.Restricted);
        node.Guard.Closed.ShouldBeFalse();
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

        var other = await site.AddNodeAsync(1);
        if (kind == ClockRollback)
        {
            // Its clock is the one that was right all the time.
            other.Clock.Ahead = TimeSpan.FromDays(100);
        }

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
            var issue = status.Issues.ShouldHaveSingleItem();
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
    public async Task LIC_U_069_A_clock_that_was_days_ahead_is_a_reason_of_its_own_and_the_other_one_keeps_its_time(LicenceIssueKind kind)
    {
        var (reason, clock) = (Reason.Of(kind), Reason.Of(ClockRollback));
        var (site, node) = await LicensedSite.CreateAsync(reason);
        using var _ = site;
        await reason.BeginAsync(node);
        var begun = (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem();

        await node.WrongClockAsync(TimeSpan.FromDays(10));
        var corrected = await node.EvaluateAsync();
        corrected.State.ShouldBe(LicenceState.Grace);
        corrected.Issues.ToDictionary(i => i.Kind, i => i.GraceUntil).ShouldBe(new Dictionary<LicenceIssueKind, DateTimeOffset?>
        {
            [kind] = begun.GraceUntil,
            [ClockRollback] = site.Time.GetUtcNow().AddDays(clock.Days),
        }, ignoreOrder: true);

        site.Time.Advance((clock.Days * _day) + _moment);
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);

        // The true time has caught up with what the clock said.
        site.Time.Advance((10 - clock.Days) * _day);
        var left = await node.EvaluateAsync();
        (left.State, left.Issues.ShouldHaveSingleItem().Since, left.Issues[0].GraceUntil).ShouldBe((LicenceState.Grace, begun.Since, begun.GraceUntil));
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

    private sealed class Away : IDbContextFactory<LicensingDbContext>
    {
        public LicensingDbContext CreateDbContext() => throw new InvalidOperationException("The database is away.");
    }
}
