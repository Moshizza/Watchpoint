using Shouldly;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Enforcement;
using Watchpoint.Licensing.Internal.UsageCalculation;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Licensing.Tests.Internal.Activation;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Validation;

/// <summary>What an honest site sees of the features, the remote hosts and the release date (#1031): lines, and no restriction.</summary>
[Trait("layer", "U")]
[Trait("spec", "LIC")]
public class UsedFeaturesTests
{
    private static async Task<LicenceStatus> LaterAsync(LicensedSite site, SiteNode node)
    {
        await node.EvaluateAsync();
        await site.PassAsync(TimeSpan.FromDays(40));
        return await node.EvaluateAsync();
    }

    [Theory]
    [InlineData(true, "running")]
    [InlineData(false, "stopped")]
    [InlineData(null, "unknown")]
    public async Task LIC_U_327_What_is_used_and_not_licensed_is_one_line_that_restricts_nothing(bool? run, string said)
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        site.Edition = "essential";
        await node.RenewAsync();
        site.Features.Now = new FeaturesInUse(new HashSet<string> { "int.salto", "opt.scripting", "opt.reports.scheduled" }, ScriptsRun: run);

        var status = await LaterAsync(site, node);

        status.State.ShouldBe(LicenceState.Licensed);
        var issue = status.Issues.ShouldHaveSingleItem();
        (issue.Kind, issue.GraceUntil, issue.Ended).ShouldBe((LicenceIssueKind.FeatureMissing, null, false));

        // Schedules are not refused when they are new: no line for them.
        ((IEnumerable<string>)issue.Details["features"]!).ShouldBe(["int.salto", "opt.scripting"]);
        issue.Details["scripts"].ShouldBe(said);

        (site.Edition, site.LicensedFeatures) = ("professional", ["int.salto"]);
        await node.RenewAsync();
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
    }

    [Fact]
    public async Task LIC_U_327_Scripts_are_named_only_when_they_are_the_matter()
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        site.Features.Now = new FeaturesInUse(new HashSet<string> { "int.salto", "opt.scripting" }, ScriptsRun: true);

        (await node.EvaluateAsync()).Issues.ShouldHaveSingleItem().Details.Keys.ShouldBe(["features"]);
    }

    [Fact]
    public async Task LIC_U_327_In_the_trial_nothing_is_said()
    {
        using var node = new ImportHarness(trial: true);
        node.Features.Now = new FeaturesInUse(new HashSet<string> { "int.salto", "int.milestone" });

        var status = await node.Validator.ValidateAsync(TestContext.Current.CancellationToken);

        (status.State, status.Issues.Count).ShouldBe((LicenceState.Trial, 0));
    }

    [Fact]
    public async Task LIC_U_328_Remote_hosts_above_the_limit_are_shown_and_restrict_nothing()
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        site.MoreQuotas = ",\"remoteHosts\":1";
        await node.RenewAsync();
        site.RemoteHosts.Count = 2;

        var status = await LaterAsync(site, node);

        status.State.ShouldBe(LicenceState.Licensed);
        var issue = status.Issues.ShouldHaveSingleItem();
        (issue.Kind, issue.GraceUntil, issue.Details["quota"], issue.Details["used"], issue.Details["limit"]).ShouldBe((LicenceIssueKind.QuotaExceeded, null, "remoteHosts", 2, 1));

        site.RemoteHosts.Count = null;
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
    }

    [Fact]
    public async Task LIC_U_328_One_more_remote_host_is_admitted_up_to_the_limit()
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        site.MoreQuotas = ",\"remoteHosts\":1";
        await node.RenewAsync();
        var guard = new RemoteHostGuard(node.Guard);

        guard.Admit(0).IsSuccess.ShouldBeTrue();
        var refused = guard.Admit(1).Error;
        (refused.Code.Value, refused.Args["used"], refused.Args["limit"]).ShouldBe((LicensingErrors.QuotaExceeded, 1, 1));

        // Nothing was ever evaluated: nothing is refused.
        using var fresh = new ImportHarness();
        new RemoteHostGuard(new LicenceGuard(fresh.Validator)).Admit(1000).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task LIC_U_331_A_version_newer_than_the_support_is_shown_and_restricts_nothing()
    {
        var (site, node) = await LicensedSite.CreateAsync();
        using var _ = site;
        site.Perpetual = new DateOnly(2026, 6, 1);
        await node.RenewAsync();

        site.ReleasedOn = new DateOnly(2026, 6, 1);
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
        site.ReleasedOn = null;
        (await node.EvaluateAsync()).Issues.ShouldBeEmpty();
        site.ReleasedOn = new DateOnly(2026, 6, 2);
        var status = await LaterAsync(site, node);

        status.State.ShouldBe(LicenceState.Licensed);
        var issue = status.Issues.ShouldHaveSingleItem();
        (issue.Kind, issue.GraceUntil, issue.Details["supportUntil"]).ShouldBe((LicenceIssueKind.SupportExpired, null, "2026-06-01"));
    }

    [Theory]
    [InlineData("2027-01-02T03:07:43+00:00", "2027-01-02")]
    [InlineData("2027-01-02T00:30:00+01:00", "2027-01-01")]
    [InlineData("2027-01-02T23:30:00-02:00", "2027-01-03")]
    [InlineData("2027-01-02T03:07:43Z", "2027-01-02")]
    [InlineData("today", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void LIC_U_329_The_release_date_is_the_day_of_the_commit_in_UTC_or_not_known(string? text, string? day) =>
        CommitReleaseDate.Read(text).ShouldBe(day is null ? null : DateOnly.ParseExact(day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));

    [Fact]
    public void LIC_U_329_This_build_knows_the_date_of_its_commit_and_another_assembly_none()
    {
        new CommitReleaseDate().GetReleaseDate().ShouldNotBeNull();
        new CommitReleaseDate(typeof(object).Assembly).GetReleaseDate().ShouldBeNull();
    }
}
