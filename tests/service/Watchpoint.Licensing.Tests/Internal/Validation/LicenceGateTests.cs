using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Kernel.Testing;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Licensing.Internal.UsageCalculation;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Licensing.Tests.Internal.Requests;
using Watchpoint.Licensing.Tests.Internal.UsageCalculation;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Validation;

public class LicenceGateTests : IDisposable
{
    private readonly TestLicensingDbContextFactory _dbFactory;
    private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider _time = TestTime.CreateProvider();
    private readonly string _tempDir;
    private readonly FakeSecretVault _vault = new();
    private readonly FakeBootstrapStore _store = new();

    public LicenceGateTests()
    {
        _dbFactory = new TestLicensingDbContextFactory(_time);
        _tempDir = Path.Combine(Path.GetTempPath(), "wp-lic-gate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    private LicenceValidator BuildValidator(IDbContextFactory<LicensingDbContext>? database = null)
    {
        var collector = new FakeFootprintCollector(FakeFootprintCollector.MatchingFootprint);
        var clockGuard = LicenceDbFixtures.Records(_dbFactory, _tempDir, _time, _vault, _store, machine: new FakeMachine(_time));
        var usage = new UsageCalculator(new FakeRegistryReader(), new FakeLicenceClassResolver(), new FakeSessionRegistry(),
            new FakeMobileUserSightings(), new FakeRemoteHostsSource(), new FakeFeatureUsageSource(), _time);
        var installationId = new InstallationIdProvider(Guid.Empty, Path.Combine(_tempDir, "installation-id"));
        var releaseDate = new FixedReleaseDateProvider(DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime));
        return new LicenceValidator(database ?? _dbFactory, collector, clockGuard, usage, installationId, releaseDate, _time, NullLogger<LicenceValidator>.Instance,
            LicenceDbFixtures.Trusted, trial: false);
    }

    private sealed class FixedReleaseDateProvider(DateOnly date) : Watchpoint.Licensing.Internal.Validation.IReleaseDateProvider
    {
        public DateOnly? GetReleaseDate() => date;
    }

    [Fact]
    public void LIC_U_044_Cached_is_null_before_the_first_validation()
    {
        var validator = BuildValidator();
        validator.Cached.ShouldBeNull();
    }

    [Fact]
    public async Task LIC_U_044_Cached_reflects_the_most_recently_computed_status()
    {
        var validator = BuildValidator();
        var status = await validator.ValidateAsync(CancellationToken.None);
        validator.Cached.ShouldBe(status);
    }

    private string StatePath => Path.Combine(_tempDir, "licensing", "record.json");

    private sealed class AwayDatabase : IDbContextFactory<LicensingDbContext>
    {
        public LicensingDbContext CreateDbContext() => throw new InvalidOperationException("The database is away.");
    }

    [Fact]
    public void LIC_U_089_Before_the_first_validation_nothing_is_restricted()
    {
        var gate = new LicenceGate(BuildValidator(), _time);

        gate.Status.State.ShouldBe(LicenceState.Unknown);
        gate.CheckQuota(QuotaName.DeviceUnits, 10_000m).Allowed.ShouldBeTrue();
        gate.IsAllowed("int.salto").ShouldBeTrue();
    }

    [Fact]
    public async Task LIC_U_090_A_restart_without_the_database_keeps_the_last_known_state_and_limits()
    {
        var document = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(quotasJson: """{"deviceUnits":10}""", featuresJson: """["int.salto"]"""));
        await LicenceDbFixtures.InsertCurrentAsync(_dbFactory, document);
        var before = await BuildValidator().ValidateAsync(TestContext.Current.CancellationToken);

        var restarted = BuildValidator(new AwayDatabase());
        var gate = new LicenceGate(restarted, _time);
        await new ValidationScheduler(restarted, new LicensingOptions(), _time, NullLogger<ValidationScheduler>.Instance)
            .RunAtStartAsync(TestContext.Current.CancellationToken);

        gate.Status.State.ShouldBe(before.State);
        gate.Status.Licence!.LicenceId.ShouldBe("LIC-2026-000123");
        gate.CheckQuota(QuotaName.DeviceUnits, 11m).Allowed.ShouldBeFalse();
        gate.CheckQuota(QuotaName.DeviceUnits, 10m).Allowed.ShouldBeTrue();
        gate.IsAllowed("int.salto").ShouldBeTrue();
        gate.IsAllowed("int.other").ShouldBeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{}")]
    public async Task LIC_U_091_A_stored_state_that_cannot_be_read_and_a_database_that_is_away_do_not_stop_the_start(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
        await File.WriteAllTextAsync(StatePath, content, TestContext.Current.CancellationToken);
        var validator = BuildValidator(new AwayDatabase());

        await new ValidationScheduler(validator, new LicensingOptions(), _time, NullLogger<ValidationScheduler>.Instance)
            .RunAtStartAsync(TestContext.Current.CancellationToken);

        new LicenceGate(validator, _time).Status.State.ShouldBe(LicenceState.Unknown);
    }

    [Fact]
    public async Task LIC_U_045_Gate_Status_reflects_the_validator_after_a_run()
    {
        var validator = BuildValidator();
        var gate = new LicenceGate(validator, _time);
        await validator.ValidateAsync(CancellationToken.None);

        gate.Status.ShouldBe(validator.Cached);
    }

    [Fact]
    public async Task LIC_U_045_IsAllowed_checks_the_resolved_feature_set()
    {
        var document = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(featuresJson: """["int.salto"]"""));
        await LicenceDbFixtures.InsertCurrentAsync(_dbFactory, document);
        var validator = BuildValidator();
        var gate = new LicenceGate(validator, _time);
        await validator.ValidateAsync(CancellationToken.None);

        gate.IsAllowed("int.salto").ShouldBeTrue();
        gate.IsAllowed("int.unknown").ShouldBeFalse();
    }

    [Fact]
    public async Task LIC_U_290_An_option_that_a_licence_does_not_have_does_not_go_on_either()
    {
        await LicenceDbFixtures.InsertCurrentAsync(_dbFactory, LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(edition: "essential",
            featuresJson: """["opt.reports.scheduled"]""")));
        var validator = BuildValidator();
        using var gate = new LicenceGate(validator, _time);
        await validator.ValidateAsync(CancellationToken.None);

        (gate.MayGoOn("opt.scripting"), gate.MayGoOn("opt.reports.scheduled")).ShouldBe((false, true));
    }

    [Fact]
    public async Task LIC_U_045_CheckQuota_reports_used_projected_limit_and_allowed()
    {
        var document = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(quotasJson: """{"deviceUnits":10}"""));
        await LicenceDbFixtures.InsertCurrentAsync(_dbFactory, document);
        var validator = BuildValidator();
        var gate = new LicenceGate(validator, _time);
        await validator.ValidateAsync(CancellationToken.None);

        var check = gate.CheckQuota(QuotaName.DeviceUnits, 12m);
        check.Limit.ShouldBe(10m);
        check.Projected.ShouldBe(12m);
        check.Allowed.ShouldBeFalse();

        var within = gate.CheckQuota(QuotaName.DeviceUnits, 5m);
        within.Allowed.ShouldBeTrue();
    }

    [Fact]
    public async Task LIC_U_045_Changed_event_fires_when_the_validator_status_changes()
    {
        var validator = BuildValidator();
        var gate = new LicenceGate(validator, _time);
        var fired = 0;
        gate.Changed += _ => fired++;

        await validator.ValidateAsync(CancellationToken.None);
        fired.ShouldBe(1);
    }

    public void Dispose()
    {
        _dbFactory.Dispose();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }

        GC.SuppressFinalize(this);
    }
}
