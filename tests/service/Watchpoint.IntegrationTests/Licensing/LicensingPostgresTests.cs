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
using Watchpoint.Secrets.Contracts;
using Watchpoint.Secrets.Internal;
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
        var vault = new FakeSecretVault();
        LicenceRecords Node(string name, DateTimeOffset at) => LicenceDbFixtures.Records(factory, Path.Combine(folder, name), new FixedTime(at), vault, node: name);
        using var ahead = Node("ahead", now.AddDays(400));
        using var here = Node("here", now);
        using var other = Node("other", now);
        await ahead.CheckAsync(Ct);
        other.BeforeWrite = async () =>
        {
            other.BeforeWrite = null;
            (await here.AcceptAsync(Payload(now.AddMinutes(-1)), Guid.CreateVersion7(), Ct)).ShouldBeTrue();
        };

        await other.CheckAsync(Ct);
        other.Clock.Behind.ShouldBeNull();
        (await here.CheckAsync(Ct)).Time.ShouldBe(now, TimeSpan.FromMinutes(1));
        here.Clock.Behind.ShouldBeNull();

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
        var time = new FixedTime(TimeProvider.System.GetUtcNow().AddTicks(3));
        var vault = new FakeSecretVault();
        using var first = LicenceDbFixtures.Records(factory, folder, time, vault);
        var written = await first.UpdateAsync(
            r => r.Raise(LicenceIssueKind.Tampered, TimeSpan.FromDays(7)) with { TrialStart = r.Time }, Ct);

        // Another node has nothing but the database.
        using var second = LicenceDbFixtures.Records(factory, folder + "-2", time, vault, node: "second");
        var read = await second.CheckAsync(Ct);

        read.TrialStart.ShouldBe(written.TrialStart);
        read.Time.ShouldBe(written.Time, TimeSpan.FromMinutes(1));
        read.Findings.ShouldBe(written.Findings);
    }

    [Fact]
    public async Task LIC_I_009_Two_nodes_that_find_or_start_the_same_thing_at_once_both_go_on()
    {
        await using var database = await postgres.CreateDatabaseAsync(nameof(LicensingPostgresTests), Ct);
        await using var services = await ServicesAsync(database);
        var factory = services.GetRequiredService<IDbContextFactory<LicensingDbContext>>();
        var folder = Directory.CreateTempSubdirectory("wp-lic-pg-").FullName;
        var now = TimeProvider.System.GetUtcNow();
        var vault = new FakeSecretVault();
        using var first = LicenceDbFixtures.Records(factory, folder, new FixedTime(now.AddMinutes(1)), vault, node: "node-a");
        using var second = LicenceDbFixtures.Records(factory, folder + "-2", new FixedTime(now), vault, node: "node-b");
        static SiteRecord Found(SiteRecord record, string node) => Findings.Reconcile(
            record with { TrialStart = record.TrialStart ?? record.Time }, node, [new LicenceIssue(LicenceIssueKind.Missing, record.Time, null, new Dictionary<string, object?>())]);
        SiteRecord? won = null;
        first.BeforeWrite = async () =>
        {
            first.BeforeWrite = null;
            won = await second.UpdateAsync(r => Found(r, "node-b"), Ct);
        };

        var late = await first.UpdateAsync(r => Found(r, "node-a"), Ct);

        late.TrialStart.ShouldBe(won!.TrialStart);
        late.Findings.ShouldBe(won.Findings);

        // Both had made a key before one of them wrote; each record is read with the one that signed it.
        (await second.CheckAsync(Ct)).Findings.ShouldBe(won.Findings);
        (await first.CheckAsync(Ct)).Findings.ShouldBe(won.Findings);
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

        var folder = Directory.CreateTempSubdirectory("wp-lic-pg-").FullName;
        using var records = LicenceDbFixtures.Records(factory, folder, new FixedTime(since), node: "node-a");

        // What an evaluation raises when it knows the start: the time of its kind.
        var term = new LicenceIssue(LicenceIssueKind.TermExpired, since, since.AddDays(30), new Dictionary<string, object?>());
        var overuse = new LicenceIssue(LicenceIssueKind.TemporaryOveruse, since, since.AddDays(20), new Dictionary<string, object?>());
        async Task<Dictionary<LicenceIssueKind, KeptFinding>> FindAsync(LicenceIssue second, int day) => Findings.Open(
            await records.UpdateAsync(r => Findings.Reconcile(r with { Time = since.AddDays(day) }, "node-a", [term, second]), Ct), "node-a");
        (await FindAsync(overuse, 0)).Values.ShouldAllBe(f => f.EndedAt == null);
        var ended = await FindAsync(overuse with { GraceUntil = since.AddDays(30) }, 25);
        ended[LicenceIssueKind.TermExpired].ShouldBe(new KeptFinding("TermExpired", "", since, since.AddDays(30), null));
        ended[LicenceIssueKind.TemporaryOveruse].ShouldBe(new KeptFinding("TemporaryOveruse", "", since, since.AddDays(20), since.AddDays(25)));

        (await FindAsync(overuse, 1))[LicenceIssueKind.TemporaryOveruse].EndedAt.ShouldBe(since.AddDays(25));
    }

    [Fact]
    public async Task LIC_I_011_A_new_master_key_and_a_vault_that_was_restored_are_no_findings()
    {
        await using var database = await postgres.CreateDatabaseAsync(nameof(LicensingPostgresTests), Ct);
        var folder = Directory.CreateTempSubdirectory("wp-lic-pg-").FullName;
        await using var services = await ServicesAsync(database, folder);
        var factory = services.GetRequiredService<IDbContextFactory<LicensingDbContext>>();
        var time = new SteppedTime();
        LicenceRecords Start() => new(factory, new LicensingOptions { DataDirectory = folder }, ActivatorUtilities.CreateInstance<RecordKeys>(services), LicenceDbFixtures.Trusted, time,
            NullLogger<LicenceRecords>.Instance);
        using (var records = Start())
        {
            await records.CheckAsync(Ct);
        }

        var keys = services.GetRequiredService<MasterKeyAccessor>();
        using var renewed = MasterKey.Generate();
        keys.Use(new MasterKeyRing(renewed, [keys.Ring.Current]));
        (await services.GetRequiredService<ISecretVault>().RewrapAllAsync(Ct)).Value.ShouldBe(1);
        time.Advance(TimeSpan.FromHours(1));
        long count;
        using (var records = Start())
        {
            var record = await records.CheckAsync(Ct);
            count = record.Count;
            record.Findings.ShouldBeEmpty();
        }

        // The vault of a backup from before the records.
        await using (var db = await factory.CreateDbContextAsync(Ct))
        {
            (await db.Database.ExecuteSqlAsync($"DELETE FROM wp_secrets.secrets", Ct)).ShouldBe(1);
        }

        using (var records = Start())
        {
            var record = await records.CheckAsync(Ct);
            record.Findings.ShouldBeEmpty();
            record.Count.ShouldBe(count + 1);
        }

        // And the disk of the server with it: the key that was put back opens the row.
        LicensingFiles.Forget(folder);
        using (var records = Start())
        {
            var record = await records.CheckAsync(Ct);
            record.Findings.ShouldBeEmpty();
            record.Count.ShouldBe(count + 2);
        }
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
        using var guard = LicenceDbFixtures.Records(factory, folder, time);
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
        using var guard = LicenceDbFixtures.Records(factory, folder, time);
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

    private static LicencePayload Payload(DateTimeOffset issued) => LicenceDocument.Parse(
        LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(issuedAt: issued.ToString("O", CultureInfo.InvariantCulture))), LicenceDbFixtures.Trusted).Value.Payload;

    private static async Task<ServiceProvider> ServicesAsync(PostgresDatabase database, string? secrets = null)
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
        if (secrets is not null)
        {
            settings["Secrets:MasterKeyProvider"] = "file";
            services.AddWatchpointSecrets(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), o => (o.DataDirectory, o.NodeId) = (secrets, "node-1"));
        }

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
