using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Validation;
using Xunit;
using static Watchpoint.Licensing.Contracts.LicenceIssueKind;

namespace Watchpoint.Licensing.Tests.Internal.Validation;

/// <summary>A state that cannot be found out (spec LIC §7), a database of an earlier day, and a finding that comes back (§10).</summary>
public class UnknownStateTests
{
    private static readonly TimeSpan _day = TimeSpan.FromDays(1);
    private static readonly TimeSpan _hour = TimeSpan.FromHours(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<LicenceStatus> RunAsync(LicensedSite site, SiteNode node, TimeSpan time)
    {
        for (var left = time; left > TimeSpan.Zero; left -= 4 * _hour)
        {
            site.Time.Advance(left < 4 * _hour ? left : 4 * _hour);
            await node.EvaluateAsync();
        }

        return await node.EvaluateAsync();
    }

    [Theory]
    [InlineData("")]
    [InlineData("file")]
    [InlineData("secrets")]
    public async Task LIC_U_200_Without_an_evaluation_the_site_is_not_restricted_for_two_weeks_of_running_then_the_site_is_restricted_until_there_is_one(string lost)
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        var away = new Away();
        node.Restart(away);

        // A database that restarts is no news.
        (await node.RunAwayAsync(0.5 * _hour)).ShouldSatisfyAllConditions(s => s.State.ShouldBe(LicenceState.Licensed), s => s.Issues.ShouldBeEmpty());
        var told = await node.RunAwayAsync(7 * _day);
        told.State.ShouldBe(LicenceState.Grace);
        told.Issues.ShouldHaveSingleItem().ShouldSatisfyAllConditions(i => i.Kind.ShouldBe(StateUnknown), i => i.Ended.ShouldBeFalse(),
            i => i.GraceUntil!.Value.ShouldBe(site.Time.GetUtcNow() + (7 * _day), _hour));
        node.Guard.Closed.ShouldBeFalse();

        // Off for a month: that is not running. One of the two places in which the node keeps it may be lost.
        if (lost == "file")
        {
            File.Delete(node.RecordFile);
        }
        else if (lost == "secrets")
        {
            node.Store.Values.TryRemove(RecordKeys.LocalRecord, out var _1).ShouldBeTrue();
        }

        node.Off(30 * _day, away);
        (await node.RunAwayAsync(6 * _day)).State.ShouldBe(LicenceState.Grace);
        node.Guard.Closed.ShouldBeFalse();
        var over = await node.RunAwayAsync(2 * _day);
        over.State.ShouldBe(LicenceState.Restricted);
        over.Issues.Single(i => i.Kind == StateUnknown).Ended.ShouldBeTrue();
        node.Guard.Closed.ShouldBeTrue();
        node.Restart(away);
        (await node.RunAwayAsync(_hour)).State.ShouldBe(LicenceState.Restricted);

        node.Restart();
        var found = await node.EvaluateAsync();
        (found.State, node.Guard.Closed).ShouldBe((LicenceState.Licensed, false));

        // After two weeks with evaluations it has two weeks again.
        await RunAsync(site, node, 14 * _day);
        node.Restart(away);
        (await node.RunAwayAsync(13 * _day)).State.ShouldBe(LicenceState.Grace);
    }

    [Fact]
    public async Task LIC_U_316_The_limits_last_known_hold_while_the_licence_cannot_be_evaluated()
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        (int?, int?, decimal?) Limits() => (node.Guard.SeatLimit(ClientKind.Desktop), node.Guard.MobileUserLimit, node.Guard.DeviceUnitLimit);
        var known = Limits();
        known.Item1.ShouldNotBeNull();
        known.Item3.ShouldBe(LicensedSite.Units);

        // Before the first evaluation of a run as well, and after it has failed.
        var away = new Away();
        node.Restart(away);
        Limits().ShouldBe(known);
        node.Guard.Includes("int.nothing").ShouldBeFalse();
        await node.RunAwayAsync(3 * _day);
        Limits().ShouldBe(known);
        node.Guard.Closed.ShouldBeFalse();

        // A node that never knew any has none.
        var joined = await site.AddNodeAsync(1);
        joined.Restart(away);
        await joined.RunAwayAsync(_hour);
        (joined.Guard.SeatLimit(ClientKind.Desktop), joined.Guard.DeviceUnitLimit, joined.Guard.Includes("int.nothing")).ShouldBe((null, null, true));
    }

    [Fact]
    public async Task LIC_U_317_Each_day_with_evaluations_gives_back_one_of_the_fourteen_without()
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        var away = new Away();
        async Task<LicenceStatus> AwayAsync(TimeSpan time)
        {
            node.Restart(away);
            var status = await node.RunAwayAsync(time);
            node.Restart();
            return status;
        }

        TimeSpan Left(LicenceStatus status) => status.Issues.Single(i => i.Kind == StateUnknown).GraceUntil!.Value - status.EvaluatedAt;
        Left(await AwayAsync(10 * _day)).ShouldBe(4 * _day, _hour);
        await node.EvaluateAsync();
        (await RunAsync(site, node, 4 * _day)).ShouldSatisfyAllConditions(s => s.State.ShouldBe(LicenceState.Licensed), s => s.Issues.ShouldBeEmpty());
        Left(await AwayAsync(2 * _day)).ShouldBe(6 * _day, _hour);

        // Switched off is no good day.
        await node.EvaluateAsync();
        node.Off(30 * _day);
        await node.EvaluateAsync();
        (await AwayAsync(5 * _day)).State.ShouldBe(LicenceState.Grace);
        (await AwayAsync(3 * _day)).State.ShouldBe(LicenceState.Restricted);

        // An evaluation ends it at once, and a database that restarts right after is no news.
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Licensed);
        (await AwayAsync(0.5 * _hour)).ShouldSatisfyAllConditions(s => s.State.ShouldBe(LicenceState.Licensed), s => s.Issues.ShouldBeEmpty());
        await node.EvaluateAsync();
        (await AwayAsync(2 * _hour)).State.ShouldBe(LicenceState.Restricted);

        // However long it lasted, two weeks give all of it back.
        await AwayAsync(20 * _day);
        await node.EvaluateAsync();
        await RunAsync(site, node, 14 * _day);
        Left(await AwayAsync(_day)).ShouldBe(13 * _day, 2 * _hour);
    }

    [Fact]
    public async Task LIC_U_201_What_was_found_runs_out_also_while_the_database_is_away_and_a_restricted_site_stays_so()
    {
        var (site, node) = await LicensedSite.CreateAsync(Reason.Of(TemporaryOveruse));
        using var _ = site;
        await site.UseAsync(LicensedSite.Units + 1);
        await node.EvaluateAsync();
        await RunAsync(site, node, 22 * _day);
        node.Restart(new Away());

        (await node.RunAwayAsync(7 * _day)).State.ShouldBe(LicenceState.Grace);
        var ended = await node.RunAwayAsync(2 * _day);
        ended.State.ShouldBe(LicenceState.Restricted);
        ended.Issues.Where(i => i.Ended).ShouldHaveSingleItem().Kind.ShouldBe(TemporaryOveruse);
        node.Guard.Closed.ShouldBeTrue();
        node.Restart(new Away());
        (await node.RunAwayAsync(_hour)).State.ShouldBe(LicenceState.Restricted);

        node.Restart();
        (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().ShouldSatisfyAllConditions(i => i.Kind.ShouldBe(TemporaryOveruse), i => i.Ended.ShouldBeTrue());
    }

    [Fact]
    public async Task LIC_U_202_A_pause_while_the_database_is_away_is_added_when_it_is_back()
    {
        var (site, node) = await LicensedSite.CreateAsync(Reason.Of(TemporaryOveruse));
        using var _ = site;
        await site.UseAsync(LicensedSite.Units + 1);
        await node.EvaluateAsync();
        await RunAsync(site, node, 10 * _day);
        var away = new Away();
        node.Restart(away);
        await node.RunAwayAsync(_day);
        node.Off(50 * _day, away);
        await node.RunAwayAsync(2 * _day);
        node.Restart(away);
        await node.RunAwayAsync(_day);

        node.Restart();
        var back = await node.EvaluateAsync();

        (back.Issues.ShouldHaveSingleItem().GraceUntil!.Value - back.EvaluatedAt).ShouldBe(16 * _day, 3 * _hour);
        (await node.EvaluateAsync()).Issues[0].GraceUntil.ShouldBe(back.Issues[0].GraceUntil);
    }

    [Fact]
    public async Task LIC_U_203_A_node_that_never_reached_the_database_has_two_weeks_and_then_its_trial()
    {
        var (site, _) = await LicensedSite.CreateAsync(Reason.Of(NodeNotLicensed));
        using var _1 = site;
        var joined = site.Nodes[1];
        var away = new Away();
        joined.Restart(away);

        (await joined.RunAwayAsync(7 * _day)).ShouldSatisfyAllConditions(s => s.State.ShouldBe(LicenceState.Grace), s => s.Licence.ShouldBeNull());
        joined.Restart(away);
        (await joined.RunAwayAsync(8 * _day)).State.ShouldBe(LicenceState.Restricted);

        joined.Restart();
        var found = await joined.EvaluateAsync();
        (found.State, found.Issues.Count).ShouldBe((LicenceState.Licensed, 0));
        joined.Audit.Records.ShouldBeEmpty();
    }

    [Fact]
    public async Task LIC_U_204_An_update_while_the_database_is_away_goes_on_from_the_files_of_the_older_version()
    {
        var (site, node) = await LicensedSite.CreateAsync(Reason.Of(TemporaryOveruse));
        using var _ = site;
        await site.UseAsync(LicensedSite.Units + 1);
        await node.EvaluateAsync();
        var before = (await RunAsync(site, node, 20 * _day)).Issues[0];
        await site.GoBackToOldVersionAsync();
        node.Restart(new Away());
        (await node.RunAwayAsync(_day)).ShouldSatisfyAllConditions(s => s.State.ShouldBe(LicenceState.Grace), s => s.Licence.ShouldNotBeNull(),
            s => s.Issues.Single(i => i.Kind == TemporaryOveruse).GraceUntil.ShouldBe(before.GraceUntil));

        node.Restart();
        var after = await node.EvaluateAsync();

        after.Issues.ShouldHaveSingleItem().GraceUntil.ShouldBe(before.GraceUntil);
        after.EvaluatedAt.ShouldBe(site.Time.GetUtcNow(), TimeSpan.FromMinutes(5));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task LIC_U_205_A_database_from_before_the_last_licence_has_two_weeks_until_that_one_is_imported_again(int kept)
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        site.Time.Advance(_day);
        await node.RenewAsync();
        await site.LoseLicencesAsync(kept);

        var status = await node.EvaluateAsync();
        status.State.ShouldBe(LicenceState.Grace);
        var issue = status.Issues.ShouldHaveSingleItem();
        issue.Kind.ShouldBe(LicenceOutdated);
        (issue.Details["licenceId"], issue.Details["version"]).ShouldBe(("LIC-2026-000123", 2));
        (await RunAsync(site, node, 13 * _day)).State.ShouldBe(LicenceState.Grace);
        (await RunAsync(site, node, 2 * _day)).State.ShouldBe(LicenceState.Restricted);

        (await node.ImportAsync(site.Licence)).IsSuccess.ShouldBeTrue();
        (await node.EvaluateAsync()).ShouldSatisfyAllConditions(s => s.State.ShouldBe(LicenceState.Licensed), s => s.Issues.ShouldBeEmpty());
    }

    [Fact]
    public async Task LIC_U_206_A_finding_that_goes_away_and_comes_back_within_a_week_goes_on_with_the_days_it_has_left()
    {
        var (site, node) = await LicensedSite.CreateAsync(Reason.Of(TemporaryOveruse));
        using var _ = site;
        async Task<LicenceStatus> UseAsync(bool over, TimeSpan time)
        {
            await site.UseAsync(over ? LicensedSite.Units + 1 : LicensedSite.Units);
            await node.EvaluateAsync();
            return await RunAsync(site, node, time);
        }

        TimeSpan Left(LicenceStatus status) => status.Issues.ShouldHaveSingleItem().GraceUntil!.Value - site.Time.GetUtcNow();
        await UseAsync(true, 10 * _day);
        (await UseAsync(false, 6 * _day)).Issues.ShouldBeEmpty();
        Left(await UseAsync(true, _day)).ShouldBe(19 * _day);
        await UseAsync(false, 4 * _hour);
        Left(await UseAsync(true, _day)).ShouldBe(18 * _day);

        // It had ended and was repaired: nobody is restricted at once, and the time does not start anew.
        (await UseAsync(true, 19 * _day)).State.ShouldBe(LicenceState.Restricted);
        (await UseAsync(false, 4 * _hour)).State.ShouldBe(LicenceState.Licensed);
        var again = await UseAsync(true, TimeSpan.Zero);
        (again.State, Left(again)).ShouldBe((LicenceState.Grace, _day));
        (await UseAsync(true, 4 * _hour)).State.ShouldBe(LicenceState.Grace);

        // That day is given once: the next time it has what was left of it, and then nothing.
        (await UseAsync(false, _day)).State.ShouldBe(LicenceState.Licensed);
        Left(await UseAsync(true, 4 * _hour)).ShouldBe(16 * _hour);
        (await UseAsync(true, _day)).State.ShouldBe(LicenceState.Restricted);
        (await UseAsync(false, 6 * _day)).State.ShouldBe(LicenceState.Licensed);
        (await UseAsync(true, TimeSpan.Zero)).State.ShouldBe(LicenceState.Restricted);
        (await UseAsync(false, TimeSpan.Zero)).State.ShouldBe(LicenceState.Licensed);

        // After more than a week it is a new one.
        await UseAsync(false, 8 * _day);
        Left(await UseAsync(true, _day)).ShouldBe(29 * _day);
    }

    [Fact]
    public async Task LIC_U_210_A_vault_that_is_restored_while_the_node_runs_gets_the_key_back_within_a_day()
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        var key = site.Vault.Secrets.ShouldHaveSingleItem().Value.Value;
        site.Vault.Secrets.Clear();

        await RunAsync(site, node, 25 * _hour);

        site.Vault.Secrets.ShouldHaveSingleItem().Value.Value.ShouldBe(key);
        node.Validator.Cached!.Issues.ShouldBeEmpty();
    }

    [Fact]
    public async Task LIC_U_211_A_check_in_of_an_older_version_during_an_update_changes_nothing_and_the_next_one_counts()
    {
        var (site, node) = await LicensedSite.CreateAsync(Reason.Of(OnlineValidationOverdue));
        using var _ = site;
        await site.CheckInAsync();
        await RunAsync(site, node, 22 * _day);

        // That version writes its row and nothing else.
        await using (var db = site.Database.CreateDbContext())
        {
            var row = await db.CheckIns.AsTracking().SingleAsync(Ct);
            row.LastSuccessAt = site.Time.GetUtcNow();
            await db.SaveChangesAsync(Ct);
        }

        (await RunAsync(site, node, 2 * _day)).Issues.ShouldHaveSingleItem().Kind.ShouldBe(OnlineValidationOverdue);
        node.Guard.Closed.ShouldBeFalse();
        await site.CheckInAsync();
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
    }
}
