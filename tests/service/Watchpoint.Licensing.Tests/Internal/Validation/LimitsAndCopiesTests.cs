using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Enforcement;
using Watchpoint.Licensing.Internal.Validation;
using Xunit;
using static Watchpoint.Licensing.Contracts.LicenceIssueKind;

namespace Watchpoint.Licensing.Tests.Internal.Validation;

/// <summary>The limits are looked at in more than one place (spec LIC §6, §10), and a licence that is used twice is told (§7).</summary>
public class LimitsAndCopiesTests
{
    private static readonly TimeSpan _day = TimeSpan.FromDays(1);
    private static readonly TimeSpan _hour = TimeSpan.FromHours(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LIC_U_212_Two_counts_that_do_not_agree_are_told_when_it_lasts()
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;

        // A change is in the database a moment before the node has it.
        site.Stored.More = 3;
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
        site.Time.Advance(TimeSpan.FromMinutes(20));
        site.Stored.More = 0;
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
        site.Stored.More = -1;
        site.Time.Advance(_hour);
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
        site.Time.Advance(_hour);
        var issue = (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem();
        (issue.Kind, issue.Details["first"], issue.Details["second"]).ShouldBe((CountsDiffer, 10m, 9m));

        // A restart does not hide it, and a count that fails repairs nothing and stops nothing.
        node.Restart();
        (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().Since.ShouldBe(issue.Since);
        site.Stored.Away = true;
        (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().GraceUntil.ShouldBe(issue.GraceUntil);
        (site.Stored.Away, site.Stored.More) = (false, 0);
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
        site.Stored.Away = true;
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Licensed);
    }

    [Fact]
    public async Task LIC_U_213_A_gate_reads_the_limits_from_the_licence_itself_and_says_when_the_evaluation_has_others()
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        await node.EvaluateAsync();
        var log = new Lines();
        var guard = new LicenceGuard(node.Validator, LicenceDbFixtures.Trusted, log);
        guard.DeviceUnitLimit.ShouldBe(LicensedSite.Units);
        log.Texts.ShouldBeEmpty();

        var limits = node.Validator.Limits;
        typeof(LicenceValidator).GetProperty(nameof(LicenceValidator.Limits))!.SetValue(node.Validator,
            limits with { Quotas = limits.Quotas! with { DeviceUnits = 5000 }, Features = new HashSet<string> { "other" } });

        (guard.DeviceUnitLimit, guard.Includes("other")).ShouldBe((LicensedSite.Units, false));
        guard.SeatLimit(ClientKind.Desktop).ShouldBe(limits.Quotas.DesktopSeats);
        var line = log.Texts.ShouldHaveSingleItem();
        line.ShouldContain("DeviceUnits = 5000");
        line.ShouldContain($"DeviceUnits = {LicensedSite.Units}");
    }

    [Fact]
    public async Task LIC_U_215_Two_machines_that_run_as_one_node_are_told_and_nothing_is_restricted()
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        await node.EvaluateAsync();
        var twin = await site.AddTwinAsync();
        for (var hour = 0; hour < 4; hour++)
        {
            await twin.EvaluateAsync();
            await node.EvaluateAsync();
            site.Time.Advance(_hour);
        }

        foreach (var one in new[] { node, twin })
        {
            one.Validator.Cached!.State.ShouldBe(LicenceState.Licensed);
            one.Validator.Cached.Issues.ShouldHaveSingleItem().ShouldSatisfyAllConditions(i => i.Kind.ShouldBe(LicenceCopied), i => i.GraceUntil.ShouldBeNull(),
                i => i.Details["seenBy"].ShouldBe("node"));
        }

        // The twin is switched off.
        site.Time.Advance(_day);
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
    }

    [Fact]
    public async Task LIC_U_216_A_restart_a_restored_database_a_second_node_and_a_process_that_still_stops_are_no_copy()
    {
        var (site, node) = await LicensedSite.CreateAsync(Reason.Of(NodeNotLicensed));
        using var _ = site;
        for (var round = 0; round < 6; round++)
        {
            foreach (var one in site.Nodes)
            {
                (await one.EvaluateAsync()).Issues.ShouldBeEmpty();
            }

            if (round % 2 == 0)
            {
                node.Restart();
            }

            var record = await OldVersion.ReadAsync(site.Database);
            await node.EvaluateAsync();
            if (round == 3)
            {
                // The database of a moment ago, with the node running on.
                await node.PutBackAsync(record);
            }

            site.Time.Advance(_hour);
        }

        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();

        // The old process still writes for some minutes after the new one has started.
        var next = await site.AddTwinAsync();
        for (var minute = 0; minute < 3; minute++)
        {
            (await next.EvaluateAsync()).Issues.ShouldBeEmpty();
            (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
            site.Time.Advance(TimeSpan.FromMinutes(1));
        }

        site.Time.Advance(_hour);
        (await next.EvaluateAsync()).Issues.ShouldBeEmpty();
    }

    [Fact]
    public async Task LIC_U_217_What_the_portal_says_about_a_second_installation_is_told()
    {
        var (site, node) = await LicensedSite.CreateAsync(Reason.Of(OnlineValidationOverdue));
        using var _ = site;
        await site.CheckInAsync();
        await FlagAsync("duplicate");
        var status = await node.EvaluateAsync();
        (status.State, status.Issues.ShouldHaveSingleItem().Kind, status.Issues[0].Details["seenBy"]).ShouldBe((LicenceState.Licensed, LicenceCopied, "portal"));

        await FlagAsync(null);
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();

        async Task FlagAsync(string? flag)
        {
            await using var db = site.Database.CreateDbContext();
            var row = db.CheckIns.Single();
            row.Flag = flag;
            db.Update(row);
            await db.SaveChangesAsync(Ct);
        }
    }

    private sealed class Lines : ILogger<LicenceGuard>
    {
        public List<string> Texts { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Texts.Add(formatter(state, exception));
    }
}
