using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.UsageCalculation;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Licensing.Tests.Internal.UsageCalculation;
using Watchpoint.Licensing.Tests.Internal.Requests;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Validation;

public class LicenceValidatorTests : IDisposable
{
    private readonly TestLicensingDbContextFactory _dbFactory;
    private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider _time = TestTime.CreateProvider();
    private readonly string _folder;
    private readonly FakeSecretVault _vault = new();
    private readonly FakeBootstrapStore _store = new();
    private readonly string _installationIdPath;
    private IReleaseDateProvider _releaseDate;

    public LicenceValidatorTests()
    {
        _dbFactory = new TestLicensingDbContextFactory(_time);
        var tempDir = Path.Combine(Path.GetTempPath(), "wp-lic-val-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        _folder = tempDir;
        _installationIdPath = Path.Combine(tempDir, "installation-id");
        File.WriteAllText(_installationIdPath, "install-1");
        _releaseDate = new FixedReleaseDateProvider(DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime));
    }

    private LicenceValidator BuildValidator(Result<Watchpoint.Licensing.Format.Footprint>? footprint = null, DateOnly? releaseDate = null, Guid siteId = default,
        string? legacyIdPath = null)
    {
        if (releaseDate is { } rd)
        {
            _releaseDate = new FixedReleaseDateProvider(rd);
        }

        var collector = new FakeFootprintCollector(footprint);
        var clockGuard = LicenceDbFixtures.Records(_dbFactory, _folder, _time, _vault, _store, machine: new FakeMachine(_time));
        var registry = new FakeRegistryReader();
        var usage = new UsageCalculator(registry, new FakeLicenceClassResolver(), new FakeSessionRegistry(), new FakeMobileUserSightings(),
            new FakeRemoteHostsSource(), new FakeFeatureUsageSource(), _time);
        var installationId = new InstallationIdProvider(siteId, legacyIdPath ?? _installationIdPath);
        return new LicenceValidator(_dbFactory, collector, clockGuard, usage, installationId, _releaseDate, _time, NullLogger<LicenceValidator>.Instance, keys: LicenceDbFixtures.Trusted, trial: false);
    }

    private sealed class FixedReleaseDateProvider(DateOnly date) : IReleaseDateProvider
    {
        public DateOnly? GetReleaseDate() => date;
    }

    [Fact]
    public async Task LIC_U_031_Footprint_matching_a_licensed_node_has_no_issue()
    {
        var document = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson());
        await LicenceDbFixtures.InsertCurrentAsync(_dbFactory, document);
        var validator = BuildValidator(FakeFootprintCollector.MatchingFootprint);

        var status = await validator.ValidateAsync(CancellationToken.None);
        status.Issues.ShouldNotContain(i => i.Kind == LicenceIssueKind.FootprintMismatch);
        status.Licence!.NodeMatches.Single().MatchedCount.ShouldBe(5);
    }

    [Fact]
    public async Task LIC_U_031_Footprint_not_matching_any_licensed_node_raises_mismatch()
    {
        var document = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson());
        await LicenceDbFixtures.InsertCurrentAsync(_dbFactory, document);
        var validator = BuildValidator(FakeFootprintCollector.NonMatchingFootprint);

        var status = await validator.ValidateAsync(CancellationToken.None);
        status.Issues.ShouldContain(i => i.Kind == LicenceIssueKind.FootprintMismatch);
    }

    [Fact]
    public async Task LIC_U_144_A_node_of_a_cluster_that_the_licence_does_not_name_has_14_days()
    {
        var ct = TestContext.Current.CancellationToken;
        await LicenceDbFixtures.InsertCurrentAsync(_dbFactory, LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(installationId: "install-1")));
        var members = new FakeMembership("a", "b");
        var (a, b) = (Member(members.Ids[0], FakeFootprintCollector.MatchingFootprint, members), Member(members.Ids[1], FakeFootprintCollector.NonMatchingFootprint, members));

        // As long as the other node has not said what it is, nobody knows more than that this one is not named.
        (await b.Validator.ValidateAsync(ct)).Issues.Select(i => i.Kind).ShouldBe([LicenceIssueKind.FootprintMismatch]);
        await a.Footprints.RecordAsync(ct);
        (await a.Validator.ValidateAsync(ct)).Issues.ShouldBeEmpty();
        var since = _time.GetUtcNow();
        var status = await b.Validator.ValidateAsync(ct);
        status.Issues.ShouldHaveSingleItem().ShouldSatisfyAllConditions(i => i.Kind.ShouldBe(LicenceIssueKind.NodeNotLicensed), i => i.GraceUntil.ShouldBe(since.AddDays(14)));
        (status.State, new NodeStanding(b.Validator).StandbyUntil).ShouldBe((LicenceState.Grace, since.AddDays(14)));
        new NodeStanding(a.Validator).StandbyUntil.ShouldBeNull("the finding belongs to one node");

        _time.Advance(TimeSpan.FromDays(15));
        (await b.Validator.ValidateAsync(ct)).State.ShouldBe(LicenceState.Restricted);
        (await a.Validator.ValidateAsync(ct)).State.ShouldBe(LicenceState.Licensed);

        // Alone it is a site whose licence names no node of it.
        var alone = Member(members.Ids[1], FakeFootprintCollector.NonMatchingFootprint, new FakeMembership("b"));
        (await alone.Validator.ValidateAsync(ct)).Issues.Select(i => i.Kind).ShouldBe([LicenceIssueKind.FootprintMismatch]);
        new NodeStanding(alone.Validator).StandbyUntil.ShouldBeNull();
    }

    [Fact]
    public async Task LIC_U_145_More_members_than_the_licence_allows_the_ones_that_came_last_are_on_standby()
    {
        var ct = TestContext.Current.CancellationToken;
        await LicenceDbFixtures.InsertCurrentAsync(_dbFactory, LicenceDbFixtures.SignedDocument(
            LicenceDbFixtures.PayloadJson(type: "onlineValidated", installationId: "install-1", quotasJson: """{"nodes":2}""")));
        var members = new FakeMembership("a", "b", "c");
        var found = new List<bool>();
        foreach (var id in members.Ids.Order(StringComparer.Ordinal))
        {
            found.Add((await Member(id, FakeFootprintCollector.NonMatchingFootprint, members).Validator.ValidateAsync(ct)).Issues.Any(i => i.Kind == LicenceIssueKind.NodeNotLicensed));
        }

        found.ShouldBe([false, false, true]);
    }

    private (LicenceValidator Validator, Watchpoint.Licensing.Internal.Requests.NodeFootprints Footprints) Member(string node, Watchpoint.Licensing.Format.Footprint footprint, FakeMembership members)
    {
        var options = new LicensingOptions { NodeId = node };
        var footprints = new Watchpoint.Licensing.Internal.Requests.NodeFootprints(_dbFactory, new FakeFootprintCollector(footprint), _time, options);
        var usage = new UsageCalculator(new FakeRegistryReader(), new FakeLicenceClassResolver(), new FakeSessionRegistry(), new FakeMobileUserSightings(),
            new FakeRemoteHostsSource(), new FakeFeatureUsageSource(), _time, cluster: members);
        return (new LicenceValidator(_dbFactory, new FakeFootprintCollector(footprint), LicenceDbFixtures.Records(_dbFactory, _folder, _time, _vault, _store, machine: new FakeMachine(_time)), usage,
            new InstallationIdProvider(Guid.Empty, _installationIdPath), _releaseDate, _time, NullLogger<LicenceValidator>.Instance, keys: LicenceDbFixtures.Trusted, trial: false, options: options,
            footprints: footprints, cluster: members), footprints);
    }

    [Fact]
    public async Task LIC_U_032_Online_validated_licence_matches_the_installation_id()
    {
        var document = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(type: "onlineValidated", installationId: "install-1"));
        await LicenceDbFixtures.InsertCurrentAsync(_dbFactory, document);
        var validator = BuildValidator();

        var status = await validator.ValidateAsync(CancellationToken.None);
        status.Issues.ShouldNotContain(i => i.Kind == LicenceIssueKind.FootprintMismatch);
    }

    [Fact]
    public async Task LIC_U_032_Online_validated_licence_with_wrong_installation_id_raises_mismatch()
    {
        var document = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(type: "onlineValidated", installationId: "some-other-install"));
        await LicenceDbFixtures.InsertCurrentAsync(_dbFactory, document);
        var validator = BuildValidator();

        var status = await validator.ValidateAsync(CancellationToken.None);
        status.Issues.ShouldContain(i => i.Kind == LicenceIssueKind.FootprintMismatch);
    }

    [Fact]
    public async Task LIC_U_087_The_installation_id_is_the_site_id_that_every_node_shares()
    {
        var site = Guid.CreateVersion7();
        var document = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(type: "onlineValidated", installationId: site.ToString().ToUpperInvariant()));
        await LicenceDbFixtures.InsertCurrentAsync(_dbFactory, document);
        var absent = _installationIdPath + ".absent";
        var validator = BuildValidator(siteId: site, legacyIdPath: absent);

        var status = await validator.ValidateAsync(TestContext.Current.CancellationToken);

        status.Issues.ShouldNotContain(i => i.Kind == LicenceIssueKind.FootprintMismatch);
        File.Exists(absent).ShouldBeFalse();
    }

    [Fact]
    public async Task LIC_U_088_A_licence_accepted_under_the_old_node_id_stays_valid_on_every_node_after_the_upgrade()
    {
        var site = Guid.CreateVersion7();
        var document = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(type: "onlineValidated", installationId: "install-1"));
        await LicenceDbFixtures.InsertCurrentAsync(_dbFactory, document);

        var upgraded = await BuildValidator(siteId: site).ValidateAsync(TestContext.Current.CancellationToken);
        var otherNode = await BuildValidator(siteId: site, legacyIdPath: _installationIdPath + ".absent").ValidateAsync(TestContext.Current.CancellationToken);

        upgraded.Issues.ShouldNotContain(i => i.Kind == LicenceIssueKind.FootprintMismatch);
        otherNode.Issues.ShouldNotContain(i => i.Kind == LicenceIssueKind.FootprintMismatch);
    }

    [Fact]
    public async Task LIC_U_095_A_build_without_a_release_key_starts_cleanly_without_a_licence()
    {
        var services = new ServiceCollection().AddLogging().AddWatchpointLicensing();
        services.ShouldNotContain(s => s.ServiceType == typeof(Watchpoint.Licensing.Format.TrustedKeys));
        typeof(LicensingOptions).GetProperties().ShouldNotContain(p => p.PropertyType == typeof(byte[]) || p.Name.Contains("LicenceKey", StringComparison.Ordinal));
        var validator = new LicenceValidator(_dbFactory, new FakeFootprintCollector(), LicenceDbFixtures.Records(_dbFactory, _folder, _time, _vault, _store, machine: new FakeMachine(_time)),
            new UsageCalculator(new FakeRegistryReader(), new FakeLicenceClassResolver(), new FakeSessionRegistry(), new FakeMobileUserSightings(),
                new FakeRemoteHostsSource(), new FakeFeatureUsageSource(), _time),
            new InstallationIdProvider(Guid.Empty, _installationIdPath), _releaseDate, _time, NullLogger<LicenceValidator>.Instance, trial: false);

        var status = await validator.ValidateAsync(TestContext.Current.CancellationToken);

        status.State.ShouldBe(LicenceState.Unlicensed);
        status.Issues.ShouldHaveSingleItem().Kind.ShouldBe(LicenceIssueKind.Missing);
    }

    [Fact]
    public async Task LIC_U_033_Subscription_past_its_term_end_is_expired()
    {
        var document = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(modelJson: """{"kind":"subscription","termEnd":"2020-01-01T00:00:00Z"}"""));
        await LicenceDbFixtures.InsertCurrentAsync(_dbFactory, document);
        var validator = BuildValidator();

        var status = await validator.ValidateAsync(CancellationToken.None);
        status.Issues.ShouldContain(i => i.Kind == LicenceIssueKind.TermExpired);
    }

    [Fact]
    public async Task LIC_U_033_Trial_past_its_expiry_is_expired()
    {
        var document = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(modelJson: """{"kind":"trial","expiresAt":"2020-01-01T00:00:00Z"}"""));
        await LicenceDbFixtures.InsertCurrentAsync(_dbFactory, document);
        var validator = BuildValidator();

        var status = await validator.ValidateAsync(CancellationToken.None);
        status.Issues.ShouldContain(i => i.Kind == LicenceIssueKind.TermExpired);
    }

    [Fact]
    public async Task LIC_U_033_Perpetual_licence_has_no_term_expiry()
    {
        var document = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(modelJson: """{"kind":"perpetual"}"""));
        await LicenceDbFixtures.InsertCurrentAsync(_dbFactory, document);
        var validator = BuildValidator();

        var status = await validator.ValidateAsync(CancellationToken.None);
        status.Issues.ShouldNotContain(i => i.Kind == LicenceIssueKind.TermExpired);
    }

    [Fact]
    public async Task LIC_U_034_Perpetual_licence_with_supportUntil_before_the_running_version_release_date_is_support_expired()
    {
        var document = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(modelJson: """{"kind":"perpetual","supportUntil":"2020-01-01"}"""));
        await LicenceDbFixtures.InsertCurrentAsync(_dbFactory, document);
        var validator = BuildValidator(releaseDate: new DateOnly(2026, 6, 1));

        var status = await validator.ValidateAsync(CancellationToken.None);
        status.Issues.ShouldContain(i => i.Kind == LicenceIssueKind.SupportExpired);
    }

    [Fact]
    public async Task LIC_U_034_Perpetual_licence_with_supportUntil_after_the_running_version_release_date_has_no_issue()
    {
        var document = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(modelJson: """{"kind":"perpetual","supportUntil":"2030-01-01"}"""));
        await LicenceDbFixtures.InsertCurrentAsync(_dbFactory, document);
        var validator = BuildValidator(releaseDate: new DateOnly(2026, 6, 1));

        var status = await validator.ValidateAsync(CancellationToken.None);
        status.Issues.ShouldNotContain(i => i.Kind == LicenceIssueKind.SupportExpired);
    }

    [Fact]
    public async Task LIC_U_035_Usage_exceeding_the_resolved_quota_is_temporary_overuse()
    {
        var document = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(quotasJson: """{"deviceUnits":1}"""));
        await LicenceDbFixtures.InsertCurrentAsync(_dbFactory, document);

        var collector = new FakeFootprintCollector(FakeFootprintCollector.MatchingFootprint);
        var clockGuard = LicenceDbFixtures.Records(_dbFactory, _folder, _time, _vault, _store, machine: new FakeMachine(_time));
        var registry = new FakeRegistryReader();
        var fullType = new Watchpoint.Model.Contracts.TypeRef(Watchpoint.Kernel.Ids.TypeId.FromTrusted("ac.door"), new Watchpoint.Model.Documents.SemVersion(1, 0, 0));
        var classes = new FakeLicenceClassResolver();
        classes.Classes[fullType] = Watchpoint.Model.Documents.LicenceClass.Full;
        registry.Devices.Add(FakeRegistryReader.MakeDevice(type: fullType));
        registry.Devices.Add(FakeRegistryReader.MakeDevice(type: fullType));
        var usage = new UsageCalculator(registry, classes, new FakeSessionRegistry(), new FakeMobileUserSightings(), new FakeRemoteHostsSource(), new FakeFeatureUsageSource(), _time);
        var validator = new LicenceValidator(_dbFactory, collector, clockGuard, usage, new InstallationIdProvider(Guid.Empty, _installationIdPath), _releaseDate, _time, NullLogger<LicenceValidator>.Instance, keys: LicenceDbFixtures.Trusted, trial: false);

        var status = await validator.ValidateAsync(CancellationToken.None);
        status.Issues.ShouldContain(i => i.Kind == LicenceIssueKind.TemporaryOveruse);
    }

    [Fact]
    public async Task LIC_U_036_StatusChanged_fires_only_when_the_status_actually_changes()
    {
        var document = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson());
        await LicenceDbFixtures.InsertCurrentAsync(_dbFactory, document);
        var validator = BuildValidator(FakeFootprintCollector.MatchingFootprint);
        var changes = new List<LicenceStatus>();
        validator.StatusChanged += changes.Add;

        await validator.ValidateAsync(CancellationToken.None); // first run: always fires (nothing cached yet)
        await validator.ValidateAsync(CancellationToken.None); // same state and issues: no second event

        changes.Count.ShouldBe(1);
    }

    [Fact]
    public async Task LIC_U_041_Concurrent_first_runs_do_not_race_on_the_first_time_clock_guard_row()
    {
        // Mirrors the host: the start-up task's RunNowAsync and the scheduler's own immediate run on start
        // can both call ValidateAsync around the same time, before any clock_guard row exists yet.
        var validator = BuildValidator(FakeFootprintCollector.MatchingFootprint);

        var first = validator.ValidateAsync(CancellationToken.None);
        var second = validator.ValidateAsync(CancellationToken.None);
        var results = await Task.WhenAll(first, second);

        results[0].State.ShouldBe(LicenceState.Unlicensed);
        results[1].State.ShouldBe(LicenceState.Unlicensed);
    }

    public void Dispose()
    {
        _dbFactory.Dispose();
        GC.SuppressFinalize(this);
    }
}
