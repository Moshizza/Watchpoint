using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Watchpoint.Audit.Contracts;
using Watchpoint.Kernel.Testing;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Activation;
using Watchpoint.Licensing.Internal.UsageCalculation;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Licensing.Tests.Internal.UsageCalculation;
using Watchpoint.Licensing.Tests.Internal.Validation;

namespace Watchpoint.Licensing.Tests.Internal.Activation;

internal sealed class RecordingAudit : IAuditSink
{
    public List<AuditRecord> Records { get; } = [];

    public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Records.Add(record);
        return ValueTask.CompletedTask;
    }
}

/// <summary>One node: an importer over a database that further nodes can share.</summary>
internal sealed class ImportHarness : IDisposable
{
    public static readonly Guid Site = Guid.CreateVersion7();

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "wp-lic-imp-" + Guid.NewGuid().ToString("N"));
    private readonly bool _ownsDatabase;

    public ImportHarness(ImportHarness? sharedWith = null, bool trial = false, string node = "node-a", Footprint? footprint = null)
    {
        Directory.CreateDirectory(_folder);
        Time = sharedWith?.Time ?? TestTime.CreateProvider();
        _ownsDatabase = sharedWith is null;
        Database = sharedWith?.Database ?? new TestLicensingDbContextFactory(Time);
        Guard = new ClockGuard(Database, Path.Combine(_folder, "clock-guard.json"), Time, new FakeMachine(Time));
        var usage = new UsageCalculator(new FakeRegistryReader(), new FakeLicenceClassResolver(), new FakeSessionRegistry(),
            new FakeMobileUserSightings(), new FakeRemoteHostsSource(), new FakeFeatureUsageSource(), Time);
        Trial = new TrialService(Database, TrialFile, Time);
        Validator = new LicenceValidator(Database, new FakeFootprintCollector(footprint ?? FakeFootprintCollector.MatchingFootprint), Guard, usage,
            new InstallationIdProvider(Site, Path.Combine(_folder, "installation-id")), new Today(Time), Time,
            NullLogger<LicenceValidator>.Instance, keys: LicenceDbFixtures.Trusted, trial: trial ? Trial : null,
            options: new LicensingOptions { NodeId = node });
        Importer = new LicenceImporter(Database, Validator, Guard, LicenceDbFixtures.Trusted, Audit, Time, NullLogger<LicenceImporter>.Instance);
    }

    public string TrialFile => Path.Combine(_folder, "trial.json");

    public string GuardFile => Path.Combine(_folder, "clock-guard.json");

    public TrialService Trial { get; }

    public FakeTimeProvider Time { get; }

    public TestLicensingDbContextFactory Database { get; }

    public ClockGuard Guard { get; }

    public LicenceValidator Validator { get; }

    public LicenceImporter Importer { get; }

    public RecordingAudit Audit { get; } = new();

    public void Dispose()
    {
        Importer.Dispose();
        Validator.Dispose();
        if (_ownsDatabase)
        {
            Database.Dispose();
        }
    }

    private sealed class Today(TimeProvider time) : IReleaseDateProvider
    {
        public DateOnly GetReleaseDate() => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
    }
}
