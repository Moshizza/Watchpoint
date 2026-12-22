using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Hosting;
using Watchpoint.Kernel.Testing;
using Watchpoint.Licensing.Internal.UsageCalculation;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Licensing.Tests.Internal.UsageCalculation;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Validation;

public class ValidationSchedulerTests : IDisposable
{
    private readonly TestLicensingDbContextFactory _dbFactory;
    private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider _time = TestTime.CreateProvider();
    private readonly string _tempDir;
    private readonly LicensingOptions _options;

    public ValidationSchedulerTests()
    {
        _dbFactory = new TestLicensingDbContextFactory(_time);
        _tempDir = Path.Combine(Path.GetTempPath(), "wp-lic-sched-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _options = new LicensingOptions { ValidationInterval = TimeSpan.FromMinutes(10) };
    }

    private LicenceValidator BuildValidator()
    {
        var collector = new FakeFootprintCollector(FakeFootprintCollector.MatchingFootprint);
        var clockGuard = new ClockGuard(_dbFactory, Path.Combine(_tempDir, "clock-guard.json"), _time);
        var usage = new UsageCalculator(new FakeRegistryReader(), new FakeLicenceClassResolver(), new FakeSessionRegistry(),
            new FakeMobileUserSightings(), new FakeRemoteHostsSource(), new FakeFeatureUsageSource(), _time);
        var installationId = new InstallationIdProvider(Path.Combine(_tempDir, "installation-id"));
        var releaseDate = new FixedReleaseDateProvider(DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime));
        return new LicenceValidator(_dbFactory, collector, clockGuard, usage, installationId, releaseDate, _time, NullLogger<LicenceValidator>.Instance);
    }

    private sealed class FixedReleaseDateProvider(DateOnly date) : IReleaseDateProvider
    {
        public DateOnly GetReleaseDate() => date;
    }

    /// <summary>Queues every <see cref="ValidationScheduler.LoopRan"/> signal, so a wait started after some runs already happened doesn't race them.</summary>
    private sealed class LoopSignal : IDisposable
    {
        private readonly System.Threading.Channels.Channel<bool> _channel = System.Threading.Channels.Channel.CreateUnbounded<bool>();
        private readonly ValidationScheduler _scheduler;

        public LoopSignal(ValidationScheduler scheduler)
        {
            _scheduler = scheduler;
            _scheduler.LoopRan += OnLoopRan;
        }

        private void OnLoopRan() => _channel.Writer.TryWrite(true);

        public async Task<bool> WaitForNextAsync(TimeSpan timeout)
        {
            var read = _channel.Reader.ReadAsync().AsTask();
            var completed = await Task.WhenAny(read, Task.Delay(timeout, TimeProvider.System));
            return completed == read;
        }

        public void Dispose() => _scheduler.LoopRan -= OnLoopRan;
    }

    [Fact]
    public void LIC_U_041_Edge_phase_runs_before_Connections_so_validation_precedes_integration_connections()
    {
        ((int)StartupPhase.Edge).ShouldBeLessThan((int)StartupPhase.Connections);
    }

    [Fact]
    public async Task LIC_U_041_RunNowAsync_runs_validation_immediately_for_the_startup_task()
    {
        var validator = BuildValidator();
        var scheduler = new ValidationScheduler(validator, _options, _time, NullLogger<ValidationScheduler>.Instance);

        var status = await scheduler.RunNowAsync(CancellationToken.None);
        status.ShouldBe(validator.Cached);
    }

    [Fact]
    public async Task LIC_U_042_Background_loop_revalidates_after_the_configured_interval()
    {
        var validator = BuildValidator();
        var scheduler = new ValidationScheduler(validator, _options, _time, NullLogger<ValidationScheduler>.Instance);
        using var signal = new LoopSignal(scheduler);
        await ((IHostedService)scheduler).StartAsync(CancellationToken.None);
        try
        {
            (await signal.WaitForNextAsync(TimeSpan.FromSeconds(2))).ShouldBeTrue(); // the immediate start-up run
            var firstEvaluatedAt = validator.Cached!.EvaluatedAt;

            _time.Advance(_options.ValidationInterval + TimeSpan.FromSeconds(1));

            (await signal.WaitForNextAsync(TimeSpan.FromSeconds(2))).ShouldBeTrue();
            validator.Cached!.EvaluatedAt.ShouldBeGreaterThan(firstEvaluatedAt);
        }
        finally
        {
            await ((IHostedService)scheduler).StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task LIC_U_043_RequestRun_triggers_an_early_revalidation_eg_after_a_licence_import()
    {
        var validator = BuildValidator();
        var scheduler = new ValidationScheduler(validator, _options, _time, NullLogger<ValidationScheduler>.Instance);
        using var signal = new LoopSignal(scheduler);
        await ((IHostedService)scheduler).StartAsync(CancellationToken.None);
        try
        {
            (await signal.WaitForNextAsync(TimeSpan.FromSeconds(2))).ShouldBeTrue(); // the immediate start-up run
            var firstEvaluatedAt = validator.Cached!.EvaluatedAt;

            scheduler.RequestRun();

            (await signal.WaitForNextAsync(TimeSpan.FromSeconds(2))).ShouldBeTrue();
            validator.Cached!.EvaluatedAt.ShouldBeGreaterThanOrEqualTo(firstEvaluatedAt);
        }
        finally
        {
            await ((IHostedService)scheduler).StopAsync(CancellationToken.None);
        }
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
