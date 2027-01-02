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
        var clockGuard = LicenceDbFixtures.Records(_dbFactory, _tempDir, _time, machine: new FakeMachine(_time));
        var usage = new UsageCalculator(new FakeRegistryReader(), new FakeLicenceClassResolver(), new FakeSessionRegistry(),
            new FakeMobileUserSightings(), new FakeRemoteHostsSource(), new FakeFeatureUsageSource(), _time);
        var installationId = new InstallationIdProvider(Guid.Empty, Path.Combine(_tempDir, "installation-id"));
        var releaseDate = new FixedReleaseDateProvider(DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime));
        return new LicenceValidator(_dbFactory, collector, clockGuard, usage, installationId, releaseDate, _time, NullLogger<LicenceValidator>.Instance, keys: LicenceDbFixtures.Trusted, trial: false);
    }

    private sealed class FixedReleaseDateProvider(DateOnly date) : IReleaseDateProvider
    {
        public DateOnly? GetReleaseDate() => date;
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

        // The "once at start" run is the host's startup task calling RunNowAsync directly; the loop itself must not
        // also validate immediately on start, or it would race the host's own storage migrations (LIC-U-041 note).
        var firstEvaluatedAt = (await scheduler.RunNowAsync(CancellationToken.None)).EvaluatedAt;

        await ((IHostedService)scheduler).StartAsync(CancellationToken.None);
        try
        {
            // Lets the loop's own task actually reach its first wait (registering the interval timer on _time)
            // before advancing; StartAsync returning is not itself a guarantee of that.
            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, TestContext.Current.CancellationToken);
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
            validator.Cached.ShouldBeNull(); // the loop has not run yet: it waits before its first validation
            scheduler.RequestRun();

            (await signal.WaitForNextAsync(TimeSpan.FromSeconds(2))).ShouldBeTrue();
            validator.Cached.ShouldNotBeNull();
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
