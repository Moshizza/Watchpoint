using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Licensing.Tests.Internal.Activation;
using Xunit;
using static Watchpoint.Licensing.Contracts.LicenceIssueKind;

namespace Watchpoint.Licensing.Tests.Internal.Validation;

/// <summary>What the clock of a server, a pause and an update do to a licensed site (spec LIC §7.6, §10).</summary>
public sealed class LicenceTimeTests
{
    private static readonly TimeSpan _hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan _day = TimeSpan.FromDays(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The node runs and evaluates every two hours.
    private static async Task<LicenceStatus> RunAsync(LicensedSite site, SiteNode node, TimeSpan time)
    {
        for (var left = time; left > TimeSpan.Zero; left -= 2 * _hour)
        {
            site.Time.Advance(left < 2 * _hour ? left : 2 * _hour);
            await node.EvaluateAsync();
        }

        return await node.EvaluateAsync();
    }

    [Theory]
    [InlineData(-9000)]
    [InlineData(-3)]
    [InlineData(20)]
    public async Task LIC_U_176_A_clock_that_is_wrong_for_some_hours_restricts_nothing_and_leaves_nothing_behind(int days)
    {
        var (site, node) = await LicensedSite.CreateAsync(Reason.Of(TermExpired), Reason.Of(OnlineValidationOverdue));
        using var _ = site;
        await RunAsync(site, node, 20 * _day);

        // The battery is flat, or the time service was wrong.
        node.Clock.Ahead = days * _day;
        node.Off(_hour);
        var wrong = await RunAsync(site, node, 10 * _hour);
        wrong.State.ShouldBe(LicenceState.Licensed);
        wrong.Issues.Select(i => (i.Kind, i.GraceUntil)).ShouldBe([(days < 0 ? ClockRollback : ClockAhead, null)]);

        node.Clock.Ahead = TimeSpan.Zero;
        var right = await RunAsync(site, node, _hour);
        (right.State, right.Issues.Count).ShouldBe((LicenceState.Licensed, 0));
        (await RunAsync(site, node, 2 * _day)).EvaluatedAt.ShouldBe(site.Time.GetUtcNow(), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task LIC_U_177_An_end_comes_also_while_the_clock_is_set_back_every_day()
    {
        var (site, node) = await LicensedSite.CreateAsync(Reason.Of(TermExpired));
        using var _ = site;
        for (var day = 0; day < 59; day++)
        {
            (await RunAsync(site, node, _day)).State.ShouldBe(LicenceState.Licensed);
            node.Clock.Ahead -= _day;
        }

        (await RunAsync(site, node, 3 * _day)).Issues.ShouldContain(i => i.Kind == TermExpired);
        (await RunAsync(site, node, 31 * _day)).State.ShouldBe(LicenceState.Restricted);
    }

    [Theory]
    [InlineData(TemporaryOveruse)]
    [InlineData(FootprintMismatch)]
    [InlineData(Unverifiable)]
    public async Task LIC_U_178_A_time_of_grace_is_a_time_of_running(LicenceIssueKind kind)
    {
        var reason = Reason.Of(kind);
        var (site, node) = await LicensedSite.CreateAsync(reason);
        using var _ = site;
        await reason.BeginAsync(node);
        await node.EvaluateAsync();
        (await RunAsync(site, node, 4 * _day)).State.ShouldBe(LicenceState.Grace);

        // Off for months, and once more: ten days are left, less the four.
        for (var pause = 0; pause < 2; pause++)
        {
            node.Off(100 * _day);
            (await RunAsync(site, node, 3 * _day)).State.ShouldBe(LicenceState.Grace);
        }

        (await RunAsync(site, node, ((reason.Days - 11) * _day) + _hour)).State.ShouldBe(LicenceState.Grace);
        (await RunAsync(site, node, 3 * _day)).State.ShouldBe(LicenceState.Restricted);

        // A restriction does not go away with a pause.
        node.Off(100 * _day);
        (await RunAsync(site, node, 2 * _day)).State.ShouldBe(LicenceState.Restricted);
    }

    [Fact]
    public async Task LIC_U_179_What_ended_while_the_server_was_off_for_months_gives_its_whole_time_from_its_return()
    {
        var (site, node) = await LicensedSite.CreateAsync(Reason.Of(TermExpired), Reason.Of(OnlineValidationOverdue));
        using var _ = site;
        node.Off(200 * _day);

        var back = await RunAsync(site, node, 2 * _day);

        back.State.ShouldBe(LicenceState.Grace);
        back.Issues.Select(i => i.Kind).ShouldBe([TermExpired, OnlineValidationOverdue], ignoreOrder: true);
        (await RunAsync(site, node, 12 * _day)).State.ShouldBe(LicenceState.Grace);
        await site.CheckInAsync();
        (await RunAsync(site, node, 16 * _day)).State.ShouldBe(LicenceState.Grace);
        (await RunAsync(site, node, 2 * _day)).State.ShouldBe(LicenceState.Restricted);
        await node.RenewAsync();
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Licensed);
    }

    [Fact]
    public async Task LIC_U_180_The_pause_of_one_node_prolongs_nothing_for_a_site_that_went_on()
    {
        var reason = Reason.Of(TemporaryOveruse);
        var (site, node) = await LicensedSite.CreateAsync(reason);
        using var _ = site;
        var other = await site.AddNodeAsync(1);
        await other.EvaluateAsync();
        await reason.BeginAsync(node);
        var until = (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().GraceUntil;

        // The first is off for twenty days; the other one runs.
        await RunAsync(site, other, 20 * _day);
        node.Off(TimeSpan.Zero);
        var back = await node.EvaluateAsync();

        back.Issues.ShouldHaveSingleItem().GraceUntil.ShouldBe(until);
        (await RunAsync(site, node, 11 * _day)).State.ShouldBe(LicenceState.Restricted);
    }

    [Fact]
    public async Task LIC_U_180_Both_nodes_off_together_prolong_the_time_once()
    {
        var reason = Reason.Of(TemporaryOveruse);
        var (site, node) = await LicensedSite.CreateAsync(reason);
        using var _ = site;
        var other = await site.AddNodeAsync(1);
        await other.EvaluateAsync();
        await reason.BeginAsync(node);
        var until = (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().GraceUntil!.Value;
        site.Time.Advance(40 * _day);
        foreach (var each in site.Nodes)
        {
            each.Off(TimeSpan.Zero);
        }

        for (var hour = 0; hour < 30; hour++)
        {
            site.Time.Advance(_hour);
            await node.EvaluateAsync();
            await other.EvaluateAsync();
        }

        foreach (var each in site.Nodes)
        {
            var status = await each.EvaluateAsync();
            status.State.ShouldBe(LicenceState.Grace);
            status.Issues.ShouldHaveSingleItem().GraceUntil!.Value.ShouldBe(until + (40 * _day), _hour);
        }
    }

    [Fact]
    public async Task LIC_U_181_After_an_update_the_records_of_the_older_version_go_on_and_its_restriction_for_a_clock_is_gone()
    {
        var (site, node) = await LicensedSite.CreateAsync(Reason.Of(TermExpired));
        using var _ = site;
        await RunAsync(site, node, 5 * _day);
        await site.GoBackToOldVersionAsync();
        await using (var db = site.Database.CreateDbContext())
        {
            db.Findings.Add(new LicenceFindingRecord
            {
                Id = Guid.CreateVersion7(), Kind = nameof(ClockRollback), Node = "node-0", Since = site.Time.GetUtcNow() - (4 * _day), EndedAt = site.Time.GetUtcNow() - _day,
            });
            await db.SaveChangesAsync(Ct);
        }

        // The update takes twenty minutes.
        node.Clock.Ahead = -2 * _day;
        node.Off(TimeSpan.FromMinutes(20));
        var behind = await node.EvaluateAsync();
        behind.State.ShouldBe(LicenceState.Licensed);
        behind.Issues.ShouldHaveSingleItem().ShouldSatisfyAllConditions(i => i.Kind.ShouldBe(ClockRollback), i => i.GraceUntil.ShouldBeNull(), i => i.Ended.ShouldBeFalse());

        node.Clock.Ahead = TimeSpan.Zero;
        (await RunAsync(site, node, _hour)).Issues.ShouldBeEmpty();
    }

    [Fact]
    public async Task LIC_U_182_The_time_goes_on_while_the_database_is_away()
    {
        var (site, node) = await LicensedSite.CreateAsync(Reason.Of(TermExpired));
        using var _ = site;
        var before = node.Time.Now;
        site.Time.Advance(3 * _day);
        node.Clock.Ahead = -2 * _day;

        node.Time.Now.ShouldBe(before + (3 * _day), _hour);
        (await node.EvaluateAsync()).EvaluatedAt.ShouldBe(before + (3 * _day), _hour);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(-3)]
    public async Task LIC_U_183_A_change_of_the_clock_is_an_event_and_an_audit_entry_once_also_when_it_cannot_be_told_at_first(int days)
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        using var scheduler = new ValidationScheduler(node.Validator, new LicensingOptions(), node.Clock, NullLogger<ValidationScheduler>.Instance);
        var (events, audit) = (new Events { Fail = true }, new RecordingAudit());
        using var watch = new ClockWatch(node.Records, scheduler, new LicensingOptions { NodeId = "node-a" }, audit, node.Clock, NullLogger<ClockWatch>.Instance, events);
        await watch.CheckAsync(Ct);
        site.Time.Advance(_hour);
        var before = node.Clock.GetUtcNow();
        node.Clock.Ahead = days * _day;

        await Should.ThrowAsync<InvalidOperationException>(() => watch.CheckAsync(Ct));
        audit.Records.ShouldBeEmpty();
        events.Fail = false;
        await watch.CheckAsync(Ct);
        await watch.CheckAsync(Ct);

        events.Changes.ShouldHaveSingleItem().ShouldBe(new SystemClockChange(before, before + (days * _day), AtStart: false));
        var entry = audit.Records.ShouldHaveSingleItem();
        entry.Action.Value.ShouldBe("licence.clockChanged");
        JsonNode.Parse(entry.Details!.Value.GetRawText())!["seconds"]!.GetValue<long>().ShouldBe(days * 86400);
    }

    [Fact]
    public async Task LIC_U_184_A_newly_issued_licence_helps_also_when_its_term_ends_before_the_time_that_a_wrong_clock_had_reached()
    {
        var (site, node) = await LicensedSite.CreateAsync(Reason.Of(TermExpired));
        using var _ = site;
        await node.WrongClockAsync(700 * _day);
        (await RunAsync(site, node, 31 * _day)).State.ShouldBe(LicenceState.Restricted);

        // The one of before has ended by the time of the licence; the next one ends on the same day, by the right time in 29 days.
        (await node.ImportAsync(site.Licence)).IsSuccess.ShouldBeFalse();
        await node.RenewAsync();

        var status = await RunAsync(site, node, 2 * _day);
        status.State.ShouldBe(LicenceState.Licensed);
        status.Issues.ShouldHaveSingleItem().Kind.ShouldBe(TermEnding, "27 days are left: announced, and nothing else is said");
        status.EvaluatedAt.ShouldBe(site.Time.GetUtcNow(), TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task LIC_U_186_A_time_of_grace_has_as_many_days_left_when_the_time_starts_again_from_now()
    {
        var reason = Reason.Of(TemporaryOveruse);
        var (site, node) = await LicensedSite.CreateAsync(reason);
        using var _ = site;
        await reason.BeginAsync(node);
        await node.EvaluateAsync();
        await RunAsync(site, node, 10 * _day);
        await node.WrongClockAsync(400 * _day);
        await node.EvaluateAsync();

        await node.RenewAsync();

        var status = await node.EvaluateAsync();
        status.State.ShouldBe(LicenceState.Grace);
        (status.Issues.ShouldHaveSingleItem().GraceUntil!.Value - site.Time.GetUtcNow()).ShouldBe(19 * _day, _hour);
        (await RunAsync(site, node, 20 * _day)).State.ShouldBe(LicenceState.Restricted);
    }

    [Theory]
    [InlineData(TemporaryOveruse)]
    [InlineData(FootprintMismatch)]
    public async Task LIC_U_188_A_stop_before_the_pause_is_counted_loses_nothing_of_the_time_of_grace(LicenceIssueKind kind)
    {
        var reason = Reason.Of(kind);
        var (site, node) = await LicensedSite.CreateAsync(reason);
        using var _ = site;
        await reason.BeginAsync(node);
        await RunAsync(site, node, 4 * _day);
        node.Off(100 * _day);
        await node.Records.CheckAsync(Ct);

        // The time is stored, and the service stops before the findings are, twice.
        site.Time.Advance(LicenceClock.Hold + _hour);
        for (var stop = 0; stop < 2; stop++)
        {
            await node.Records.CheckAsync(Ct);
            node.Restart();
        }

        var back = await node.EvaluateAsync();
        back.State.ShouldBe(LicenceState.Grace);
        var left = back.Issues.ShouldHaveSingleItem().GraceUntil!.Value - back.EvaluatedAt;
        left.ShouldBe((reason.Days - 4) * _day, _day + (2 * _hour));

        // Counted once.
        node.Restart();
        (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().GraceUntil.ShouldBe(back.Issues[0].GraceUntil);
    }

    private sealed class Events : ILicenceClockEvents
    {
        public bool Fail { get; set; }

        public List<SystemClockChange> Changes { get; } = [];

        public Task PublishAsync(SystemClockChange change, CancellationToken ct)
        {
            if (Fail)
            {
                throw new InvalidOperationException("The event log is away.");
            }

            Changes.Add(change);
            return Task.CompletedTask;
        }
    }
}
