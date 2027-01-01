using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Licensing;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Activation;
using Watchpoint.Licensing.Internal.Portal;
using Watchpoint.Licensing.Internal.Requests;
using Watchpoint.Licensing.Internal.UsageCalculation;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Licensing.Tests.Internal.Portal;
using Watchpoint.Licensing.Tests.Internal.Requests;
using Watchpoint.Licensing.Tests.Internal.UsageCalculation;
using Watchpoint.Licensing.Tests.Internal.Validation;
using Watchpoint.Storage.Contracts;
using Watchpoint.Storage.Postgres;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Licensing;

[Trait("layer", "I")]
[Trait("spec", "LIC")]
public sealed class LicensingPostgresTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LIC_I_007_A_check_that_read_before_a_reset_cannot_write_after_it_and_one_row_is_current()
    {
        await using var database = await postgres.CreateDatabaseAsync(nameof(LicensingPostgresTests), Ct);
        await using var services = await ServicesAsync(database);
        var factory = services.GetRequiredService<IDbContextFactory<LicensingDbContext>>();
        var folder = Directory.CreateTempSubdirectory("wp-lic-pg-").FullName;
        var now = TimeProvider.System.GetUtcNow();
        using var ahead = new ClockGuard(factory, Path.Combine(folder, "ahead.json"), new FixedTime(now.AddDays(400)));
        using var here = new ClockGuard(factory, Path.Combine(folder, "here.json"), new FixedTime(now));
        using var other = new ClockGuard(factory, Path.Combine(folder, "other.json"), new FixedTime(now));
        await ahead.CheckAsync(Ct);
        other.BeforeWrite = async () =>
        {
            other.BeforeWrite = null;
            (await here.ResetAsync(Ct)).ShouldBeTrue();
        };

        (await other.CheckAsync(Ct)).RolledBack.ShouldBeFalse();
        (await here.CheckAsync(Ct)).RolledBack.ShouldBeFalse();

        await using var db = await factory.CreateDbContextAsync(Ct);
        db.Licences.Add(Row(now));
        await db.SaveChangesAsync(Ct);
        db.Licences.Add(Row(now));
        var second = await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        second.InnerException.ShouldBeOfType<PostgresException>().SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
    }

    [Fact]
    public async Task LIC_I_008_Findings_and_the_trial_are_read_back_as_they_were_written()
    {
        await using var database = await postgres.CreateDatabaseAsync(nameof(LicensingPostgresTests), Ct);
        await using var services = await ServicesAsync(database);
        var factory = services.GetRequiredService<IDbContextFactory<LicensingDbContext>>();
        var folder = Directory.CreateTempSubdirectory("wp-lic-pg-").FullName;
        var started = new FixedTime(TimeProvider.System.GetUtcNow().AddTicks(3));
        var trial = new TrialService(factory, Path.Combine(folder, "trial.json"), started);
        var first = await trial.EnsureAsync("site", everLicensed: false, Ct);
        File.Delete(Path.Combine(folder, "trial.json"));

        var again = await trial.EnsureAsync("site", everLicensed: false, Ct);

        again.ShouldBe(new TrialState(first.StartedAt, Tampered: false));

        await using var db = await factory.CreateDbContextAsync(Ct);
        var raised = new LicenceIssue(LicenceIssueKind.Tampered, first.StartedAt!.Value, null, new Dictionary<string, object?>());
        await Findings.ReconcileAsync(factory, "node-a", [raised], raised.Since, LicencePause.None, Ct);
        (await Findings.OpenAsync(db, "node-b", Ct))[LicenceIssueKind.Tampered].Since.ShouldBe(raised.Since);
        await Findings.ClearTamperedAsync(db, raised.Since, Ct);
        (await Findings.OpenAsync(db, "node-a", Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task LIC_I_009_Two_nodes_that_find_or_start_the_same_thing_at_once_both_go_on()
    {
        await using var database = await postgres.CreateDatabaseAsync(nameof(LicensingPostgresTests), Ct);
        await using var services = await ServicesAsync(database);
        var factory = services.GetRequiredService<IDbContextFactory<LicensingDbContext>>();
        var folder = Directory.CreateTempSubdirectory("wp-lic-pg-").FullName;
        var now = TimeProvider.System.GetUtcNow();
        var first = new TrialService(factory, Path.Combine(folder, "a.json"), new FixedTime(now));
        var second = new TrialService(factory, Path.Combine(folder, "b.json"), new FixedTime(now.AddSeconds(1)));
        TrialState? won = null;
        first.BeforeStore = async () =>
        {
            first.BeforeStore = null;
            won = await second.EnsureAsync("site", everLicensed: false, Ct);
        };

        (await first.EnsureAsync("site", everLicensed: false, Ct)).ShouldBe(won);

        var raised = new LicenceIssue(LicenceIssueKind.Missing, won!.StartedAt!.Value, null, new Dictionary<string, object?>());
        var later = raised with { Since = raised.Since.AddMinutes(1) };
        var interfered = false;
        var since = await Findings.ReconcileAsync(factory, "node-a", [later], later.Since, LicencePause.None, Ct, async () =>
        {
            if (!interfered)
            {
                interfered = true;
                await Findings.ReconcileAsync(factory, "node-b", [raised], raised.Since, LicencePause.None, Ct);
            }
        });

        since[LicenceIssueKind.Missing].Since.ShouldBe(raised.Since);
    }

    [Fact]
    public async Task LIC_I_010_A_finding_whose_time_has_ended_is_read_back_so_also_one_of_an_older_version()
    {
        await using var database = await postgres.CreateDatabaseAsync(nameof(LicensingPostgresTests), Ct);
        await using var services = await ServicesAsync(database);
        var factory = services.GetRequiredService<IDbContextFactory<LicensingDbContext>>();
        var since = TimeProvider.System.GetUtcNow();
        since = since.AddTicks(-(since.Ticks % TimeSpan.TicksPerMicrosecond));
        await using (var db = await factory.CreateDbContextAsync(Ct))
        {
            await db.Database.ExecuteSqlAsync(
                $"INSERT INTO wp_licensing.licence_findings (id, kind, node, since) VALUES ({Guid.CreateVersion7()}, 'TermExpired', '', {since})", Ct);
        }

        // What an evaluation raises when it knows the start: the time of its kind.
        var term = new LicenceIssue(LicenceIssueKind.TermExpired, since, since.AddDays(30), new Dictionary<string, object?>());
        var overuse = new LicenceIssue(LicenceIssueKind.TemporaryOveruse, since, since.AddDays(20), new Dictionary<string, object?>());
        (await Findings.ReconcileAsync(factory, "node-a", [term, overuse], since, LicencePause.None, Ct)).Values.ShouldAllBe(f => !f.Ended);
        var longer = overuse with { GraceUntil = since.AddDays(30) };
        var ended = await Findings.ReconcileAsync(factory, "node-a", [term, longer], since.AddDays(25), LicencePause.None, Ct);
        ended[LicenceIssueKind.TermExpired].ShouldBe((since, since.AddDays(30), false));
        ended[LicenceIssueKind.TemporaryOveruse].ShouldBe((since, since.AddDays(20), true));

        var earlier = await Findings.ReconcileAsync(factory, "node-b", [term, overuse], since.AddDays(1), LicencePause.None, Ct);
        earlier[LicenceIssueKind.TemporaryOveruse].Ended.ShouldBeTrue();
    }

    [Fact]
    public async Task LIC_I_004_Offline_a_request_file_is_answered_by_a_licence_file_that_imports()
    {
        await using var database = await postgres.CreateDatabaseAsync(nameof(LicensingPostgresTests), Ct);
        await using var services = await ServicesAsync(database);
        var factory = services.GetRequiredService<IDbContextFactory<LicensingDbContext>>();
        var folder = Directory.CreateTempSubdirectory("wp-lic-pg-").FullName;
        var time = TimeProvider.System;
        var user = UserId.From(Guid.CreateVersion7());
        var installation = new InstallationIdProvider(Guid.CreateVersion7(), Path.Combine(folder, "installation-id"));
        var audit = new RecordingAudit();
        using var usage = new UsageCalculator(new FakeRegistryReader(), new FakeLicenceClassResolver(), new FakeSessionRegistry(),
            new FakeMobileUserSightings(), new FakeRemoteHostsSource(), new FakeFeatureUsageSource(), time);
        using var guard = new ClockGuard(factory, Path.Combine(folder, "guard.json"), time);
        using var validator = new LicenceValidator(factory, new FakeFootprintCollector(), guard, usage, installation,
            new TodayReleaseDateProvider(time), time, NullLogger<LicenceValidator>.Instance, keys: LicenceDbFixtures.Trusted);
        using var importer = new LicenceImporter(factory, validator, guard, LicenceDbFixtures.Trusted, audit, time,
            NullLogger<LicenceImporter>.Instance);
        var requests = new LicenceRequests(factory,
            new NodeFootprints(factory, new FakeFootprintCollector(), time, new LicensingOptions { NodeId = "node-1" }), usage, installation, new FakeRegistryReader(),
            new InstallationKey(factory, new FakeSecretVault(), audit), audit, time);

        var prepared = (await requests.PrepareAsync(new RequestForm(RequestKind.Activation, "ORDER-1", null, null), user, Ct)).Value;
        var file = (await requests.SaveFileAsync(prepared.Id, user, Ct)).Value;

        // The portal: it verifies the file and licenses the nodes the request names.
        var received = LicenceRequestFile.Verify(file);
        received.IsSuccess.ShouldBeTrue();
        using var request = JsonDocument.Parse(received.Value.Document);
        var licence = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(
            issuedAt: time.GetUtcNow().AddMinutes(-1).ToString("O", CultureInfo.InvariantCulture),
            installationId: request.RootElement.GetProperty("site").GetProperty("installationId").GetString()!,
            nodesJson: request.RootElement.GetProperty("nodes").GetRawText()));

        var imported = await importer.ImportAsync(licence, user, Ct);

        imported.IsSuccess.ShouldBeTrue(imported.IsSuccess ? string.Empty : imported.Error.Code.Value);
        (await requests.GetAsync(prepared.Id, Ct)).Value.Document.ShouldBe(prepared.Document);
    }

    [Fact]
    public async Task LIC_I_003_Online_a_request_is_sent_answered_and_the_licence_imported()
    {
        await using var database = await postgres.CreateDatabaseAsync(nameof(LicensingPostgresTests), Ct);
        await using var services = await ServicesAsync(database);
        var factory = services.GetRequiredService<IDbContextFactory<LicensingDbContext>>();
        var folder = Directory.CreateTempSubdirectory("wp-lic-pg-").FullName;
        var time = new SteppedTime();
        var user = UserId.From(Guid.CreateVersion7());
        var installation = new InstallationIdProvider(Guid.CreateVersion7(), Path.Combine(folder, "installation-id"));
        var audit = new RecordingAudit();
        using var usage = new UsageCalculator(new FakeRegistryReader(), new FakeLicenceClassResolver(), new FakeSessionRegistry(),
            new FakeMobileUserSightings(), new FakeRemoteHostsSource(), new FakeFeatureUsageSource(), time);
        using var guard = new ClockGuard(factory, Path.Combine(folder, "guard.json"), time);
        using var validator = new LicenceValidator(factory, new FakeFootprintCollector(), guard, usage, installation,
            new TodayReleaseDateProvider(time), time, NullLogger<LicenceValidator>.Instance, keys: LicenceDbFixtures.Trusted);
        using var importer = new LicenceImporter(factory, validator, guard, LicenceDbFixtures.Trusted, audit, time,
            NullLogger<LicenceImporter>.Instance);
        var key = new InstallationKey(factory, new FakeSecretVault(), audit);
        var requests = new LicenceRequests(factory,
            new NodeFootprints(factory, new FakeFootprintCollector(), time, new LicensingOptions { NodeId = "node-1" }), usage,
            installation, new FakeRegistryReader(), key, audit, time);
        using var portal = new FakePortal();
        using var client = new PortalClient(FakePortal.Address, portal);
        var online = new OnlineRequests(factory, client, key, importer, audit, time);
        var prepared = (await requests.PrepareAsync(new RequestForm(RequestKind.Activation, "ORDER-1", null, null), user, Ct)).Value;
        string? received = null;
        portal.Answer = (method, _, body) =>
        {
            if (method == HttpMethod.Post)
            {
                received = LicenceRequestFile.Verify(body).Value.Document;
                return (System.Net.HttpStatusCode.OK, $$"""{"requestId":"{{prepared.Id}}"}""");
            }

            using var request = JsonDocument.Parse(received!);
            var licence = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(
                issuedAt: time.GetUtcNow().AddMinutes(-30).ToString("O", CultureInfo.InvariantCulture),
                installationId: request.RootElement.GetProperty("site").GetProperty("installationId").GetString()!,
                nodesJson: request.RootElement.GetProperty("nodes").GetRawText()));
            return (System.Net.HttpStatusCode.OK, JsonSerializer.Serialize(new { status = "issued", licence }));
        };

        (await online.SubmitAsync(prepared.Id, prepared.Sha256, user, Ct)).IsSuccess.ShouldBeTrue();
        time.Advance(TimeSpan.FromMinutes(20));
        await online.PollDueAsync(Ct);

        (await requests.ListAsync(Ct)).ShouldHaveSingleItem().Status.ShouldBe("issued");
        await using var db = await factory.CreateDbContextAsync(Ct);
        (await db.Licences.SingleAsync(Ct)).Current.ShouldBeTrue();
    }

    private static LicenceRecord Row(DateTimeOffset at) =>
        new() { Id = Guid.CreateVersion7(), LicenceId = "LIC-1", Version = 1, Document = "{}", ImportedAt = at, Current = true };

    private static async Task<ServiceProvider> ServicesAsync(PostgresDatabase database)
    {
        var cs = new NpgsqlConnectionStringBuilder(database.ConnectionString);
        var settings = new Dictionary<string, string?>
        {
            ["Database:Databases:default:Host"] = cs.Host,
            ["Database:Databases:default:Port"] = cs.Port.ToString(CultureInfo.InvariantCulture),
            ["Database:Databases:default:Name"] = cs.Database,
            ["Database:Databases:default:Username"] = cs.Username,
            ["Database:Databases:default:PasswordDev"] = cs.Password,
            ["Database:Databases:default:Tls"] = "Disable",
            ["Database:AllowInsecureRemote"] = "true",
        };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWatchpointStorage(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), isDevelopment: true);
        services.AddPostgresStorage();
        services.AddWatchpointLicensing();
        var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IStorageStartup>().MigrateAsync(Ct);
        return provider;
    }

    private sealed class RecordingAudit : IAuditSink
    {
        public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default) => ValueTask.CompletedTask;
    }

    private sealed class SteppedTime : TimeProvider
    {
        private TimeSpan _ahead;

        public void Advance(TimeSpan by) => _ahead += by;

        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + _ahead;
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
