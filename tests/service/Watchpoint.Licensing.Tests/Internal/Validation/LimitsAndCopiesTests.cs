using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Enforcement;
using Watchpoint.Licensing.Internal.Notices;
using Watchpoint.Licensing.Tests.Internal.UsageCalculation;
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
    public async Task LIC_U_212_Two_counts_that_do_not_agree_are_told_when_it_lasts_and_restrict_nothing()
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;

        // A change is in the database a moment before the node has it.
        site.Stored.More = -3;
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
        site.Time.Advance(TimeSpan.FromMinutes(20));
        site.Stored.More = 0;
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
        site.Stored.More = -1;
        site.Time.Advance(_hour);
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
        site.Time.Advance(_hour);
        var issue = (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem();
        (issue.Kind, issue.GraceUntil, issue.Details["first"], issue.Details["second"]).ShouldBe((CountsDiffer, null, 10m, 9m));

        // A restart does not hide it, and a count that fails repairs nothing and stops nothing.
        node.Restart();
        (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().Since.ShouldBe(issue.Since);
        site.Stored.Away = true;
        (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().Since.ShouldBe(issue.Since);
        site.Stored.Away = false;
        await site.PassAsync(40 * _day);
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Licensed);
        site.Stored.More = 0;
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
        site.Stored.Away = true;
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(2, -2)]
    public async Task LIC_U_219_The_larger_of_two_counts_is_held_against_the_limit_when_it_lasts(int inMemory, int moreStored)
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        await site.UseAsync(LicensedSite.Units + inMemory);
        site.Stored.More = moreStored;
        if (inMemory == 0)
        {
            (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
        }

        await node.EvaluateAsync();
        site.Time.Advance(LicenceValidator.CountsSettle);
        var status = await node.EvaluateAsync();

        (status.State, string.Join(' ', status.Issues.Select(i => i.Kind).Order())).ShouldBe((LicenceState.Grace, "TemporaryOveruse CountsDiffer"));
        status.Issues.Single(i => i.Kind == TemporaryOveruse).Details["used"].ShouldBe(LicensedSite.Units + 2m);
        await site.PassAsync(31 * _day);
        (await node.EvaluateAsync()).State.ShouldBe(LicenceState.Restricted);
    }

    [Fact]
    public async Task LIC_U_220_A_node_whose_counts_agree_does_not_close_what_another_node_found()
    {
        var (site, node) = await LicensedSite.CreateAsync(Reason.Of(NodeNotLicensed));
        using var _ = site;
        var other = site.Nodes.Single(n => n != node);
        site.Stored.More = -1;
        await node.EvaluateAsync();
        site.Time.Advance(LicenceValidator.CountsSettle);
        var since = (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().Since;

        site.Stored.More = 0;
        (await other.EvaluateAsync()).Issues.ShouldBeEmpty();
        (await OldVersion.ReadAsync(site.Database)).Findings.ShouldHaveSingleItem().ShouldSatisfyAllConditions(f => f.Kind.ShouldBe(nameof(CountsDiffer)), f => f.Node.ShouldBe(node.Id));
        site.Stored.More = -1;
        site.Time.Advance(TimeSpan.FromMinutes(10));
        (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().Since.ShouldBe(since);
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

        // What was said about a licence that is no longer here says nothing about this one.
        await FlagAsync("duplicate", "L-before");
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();

        async Task FlagAsync(string? flag, string? licence = null)
        {
            await using var db = site.Database.CreateDbContext();
            var row = db.CheckIns.Single();
            (row.Flag, row.LicenceId) = (flag, licence ?? row.LicenceId);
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

    [Fact]
    public async Task LIC_U_318_A_licence_for_another_installation_on_the_licensed_hardware_is_told_and_restricts_nothing()
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        site.LicensedInstallation = Guid.NewGuid();
        await node.RenewAsync();

        for (var day = 0; day < 100; day++)
        {
            site.Time.Advance(_day);
            await node.EvaluateAsync();
        }

        var status = node.Validator.Cached!;
        status.State.ShouldBe(LicenceState.Licensed);
        status.Issues.ShouldHaveSingleItem().ShouldSatisfyAllConditions(i => i.Kind.ShouldBe(OtherInstallation), i => i.GraceUntil.ShouldBeNull());
        LicenceDue.Of(status, site.Time.GetUtcNow()).ShouldBeEmpty();

        // On other hardware that is what is said, once.
        await node.MoveAsync(FakeFootprintCollector.NonMatchingFootprint);
        (await node.EvaluateAsync()).Issues.Select(i => i.Kind).ShouldBe([FootprintMismatch]);
        await node.MoveAsync(FakeFootprintCollector.MatchingFootprint);

        site.LicensedInstallation = Activation.ImportHarness.Site;
        await node.RenewAsync();
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("192.0.2.1", "192.0.2.2", true)]
    [InlineData("2001:db8:1::1", "2001:db8:2::1", true)]
    [InlineData("192.0.2.1", "192.0.2.1", false)]
    [InlineData("192.0.2.1", "::ffff:192.0.2.1", false)]
    [InlineData("192.0.2.1", "2001:db8:1::1", false)]
    [InlineData("2001:db8:1::1", "2001:db8:1::2", false)]
    [InlineData("192.0.2.1", null, false)]
    public async Task LIC_U_319_A_client_in_use_from_two_addresses_is_told_when_it_lasts_and_restricts_nothing(string one, string? other, bool told)
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        async Task<LicenceStatus> UseAsync(TimeSpan time, params (string Client, string? Address)[] clients)
        {
            site.Sessions.Active.Clear();
            site.Sessions.Active.AddRange(clients.Select(c => FakeSessionRegistry.Make(ClientKind.Desktop, c.Client) with { RemoteIp = c.Address }));
            for (var left = time; left > TimeSpan.Zero; left -= TimeSpan.FromMinutes(10))
            {
                site.Time.Advance(TimeSpan.FromMinutes(10));
                for (var i = 0; i < site.Sessions.Active.Count; i++)
                {
                    site.Sessions.Active[i] = site.Sessions.Active[i] with { LastActivityAt = site.Time.GetUtcNow() };
                }

                await node.EvaluateAsync();
            }

            return node.Validator.Cached!;
        }

        // Two clients are two computers.
        (await UseAsync(2 * _hour, ("a", one), ("b", other))).Issues.ShouldBeEmpty();
        (await UseAsync(_hour / 2, ("a", one), ("a", other))).Issues.ShouldBeEmpty();
        var status = await UseAsync(_hour, ("a", one), ("a", other));
        status.State.ShouldBe(LicenceState.Licensed);
        status.Issues.Select(i => i.Kind).ShouldBe(told ? [ClientAtTwoAddresses] : []);

        // A computer that changed its network leaves a session behind, which nobody uses.
        var left = site.Sessions.Active[0];
        for (var minute = 0; minute < 60; minute += 10)
        {
            site.Time.Advance(TimeSpan.FromMinutes(10));
            site.Sessions.Active[0] = left;
            site.Sessions.Active[1] = site.Sessions.Active[1] with { LastActivityAt = site.Time.GetUtcNow() };
            await node.EvaluateAsync();
        }

        node.Validator.Cached!.Issues.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(null, 30)]
    [InlineData(-10, 30)]
    [InlineData(20, 10)]
    [InlineData(31, 0)]
    public async Task LIC_U_320_A_trial_does_not_begin_later_than_the_configuration(int? daysAgo, int left)
    {
        DateTimeOffset? first = null;
        using var site = new Activation.ImportHarness(trial: true, first: new FirstVersion(() => new FakeVersions(first)));
        var now = site.Time.GetUtcNow();
        first = daysAgo is { } days ? now.AddDays(-days) : null;

        var status = await site.Validator.ValidateAsync(Ct);

        status.State.ShouldBe(left > 0 ? LicenceState.Trial : LicenceState.Unlicensed);
        if (left > 0)
        {
            (status.Licence!.ValidUntil!.Value - now).ShouldBe(TimeSpan.FromDays(left), TimeSpan.FromMinutes(1));
        }
    }
}
