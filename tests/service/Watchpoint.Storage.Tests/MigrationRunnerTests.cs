using Shouldly;
using Watchpoint.Storage.Contracts;
using Watchpoint.Storage.Internal;
using Watchpoint.Testing.Logging;
using Xunit;
using static Watchpoint.Storage.Tests.StorageTestHost;

namespace Watchpoint.Storage.Tests;

[Trait("layer", "U")]
[Trait("spec", "STO")]
public sealed class MigrationRunnerTests
{
    private static readonly Guid _node = Guid.NewGuid();
    private readonly DatabaseGate _gate = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task STO_U_012_Migration_order_follows_registrations()
    {
        var provider = new FakeStorageProvider();
        var migrator = new RecordingMigrator(provider.Events);
        var runner = Runner(provider, migrator, Registration("Gamma", 3), Registration("Alpha", 1), Registration("Beta", 2));

        await runner.RunAsync(Ct);

        provider.Events.ShouldBe(["lock default", "enter 1.2", "bootstrap default [wp_alpha,wp_beta,wp_gamma]", "migrate Alpha", "migrate Beta", "migrate Gamma", "install revisions", "unlock default"]);
    }

    [Fact]
    public async Task STO_U_013_Migration_failure_stops_and_releases_lock()
    {
        using var logs = new LogCollector();
        var provider = new FakeStorageProvider();
        var migrator = new RecordingMigrator(provider.Events) { FailOn = "Beta" };
        var runner = Runner(provider, migrator, logs, Registration("Alpha", 1), Registration("Beta", 2), Registration("Gamma", 3));

        var ex = await Should.ThrowAsync<StorageStartupException>(() => runner.RunAsync(Ct));

        ex.Error.Code.Value.ShouldBe(StorageErrors.MigrationFailedCode);
        ex.Error.Args["module"].ShouldBe("Beta");
        ex.Error.Args["migration"].ShouldBe("20260101_Second");
        ex.ExitCode.ShouldBe(StorageStartupException.Software);
        provider.Events.ShouldBe(["lock default", "enter 1.2", "bootstrap default [wp_alpha,wp_beta,wp_gamma]", "migrate Alpha", "migrate Beta", "unlock default"]);
        logs.WithEventId(1211).ShouldHaveSingleItem().Properties["Module"].ShouldBe("Beta");
        logs.WithEventId(1210).ShouldHaveSingleItem().Properties["Module"].ShouldBe("Alpha");
    }

    [Theory]
    [InlineData("1.4.0.0")]
    [InlineData("2.0.0.0")]
    public async Task CLU_U_075_A_program_that_does_not_understand_the_database_changes_nothing(string database)
    {
        using var logs = new LogCollector();
        var provider = new FakeStorageProvider();
        provider.Versions.Database = Version.Parse(database);

        var ex = await Should.ThrowAsync<StorageStartupException>(() => Runner(provider, new RecordingMigrator(provider.Events), logs, Registration("Alpha", 1)).RunAsync(Ct));

        (ex.Error.Code.Value, ex.ExitCode).ShouldBe((StorageErrors.ProgramTooOldCode, StorageStartupException.Software));
        (ex.Error.Args["program"], ex.Error.Args["database"]).ShouldBe(("1.2", database));
        provider.Events.ShouldBe(["lock default", "unlock default"]);
        _gate.Opened.IsCompleted.ShouldBeFalse("nobody else writes either");
        logs.WithEventId(1227).ShouldHaveSingleItem().RenderedMessage.ShouldContain($"Install Watchpoint {database}");
    }

    [Theory]
    [InlineData(null, "1.2")]
    [InlineData("0.3", "1.2")]
    [InlineData("1.0", "1.2")]
    [InlineData("1.2", "1.2")]
    public async Task CLU_U_075_A_database_of_any_older_version_is_migrated(string? database, string after)
    {
        var provider = new FakeStorageProvider();
        provider.Versions.Database = database is null ? null : Version.Parse(database);

        // Its own entry of before the update, and nodes of the neighbouring versions.
        provider.Versions.Running.AddRange([new(_node, "node-1", new Version(1, 0)), new(Guid.NewGuid(), "node-2", new Version(1, 1)), new(Guid.NewGuid(), "node-3", new Version(1, 3))]);

        await Runner(provider, new RecordingMigrator(provider.Events), Registration("Alpha", 1)).RunAsync(Ct);

        provider.Events.ShouldContain("migrate Alpha");
        _gate.Opened.IsCompleted.ShouldBeTrue();
        (await _gate.IsNewerAsync(Ct)).ShouldBeFalse();
        provider.Versions.Database.ShouldBe(Version.Parse(after));

        // Another node is updated while this one runs.
        provider.Versions.Database = new Version(1, 3);
        (await _gate.IsNewerAsync(Ct)).ShouldBeTrue();
    }

    [Fact]
    public async Task CLU_U_076_A_database_is_not_migrated_under_a_running_node_that_would_not_understand_it()
    {
        using var logs = new LogCollector();
        var provider = new FakeStorageProvider();
        provider.Versions.Database = new Version(1, 1);
        provider.Versions.Running.AddRange([new(Guid.NewGuid(), "node-2", new Version(1, 0)), new(Guid.NewGuid(), "node-3", new Version(1, 1))]);
        var runner = Runner(provider, new RecordingMigrator(provider.Events), logs, Registration("Alpha", 1));

        var ex = await Should.ThrowAsync<StorageStartupException>(() => runner.RunAsync(Ct));

        (ex.Error.Code.Value, ex.ExitCode).ShouldBe((StorageErrors.NodesTooOldCode, StorageStartupException.TempFail));
        ex.Error.Args["nodes"].ShouldBe("node-2 (1.0)");
        provider.Events.ShouldBe(["lock default", "unlock default"]);
        logs.WithEventId(1228).ShouldHaveSingleItem();

        provider.Versions.Running.RemoveAt(0);
        await runner.RunAsync(Ct);
        provider.Events.ShouldContain("migrate Alpha");
    }

    [Fact]
    public async Task CLU_U_075_An_older_program_only_looks_at_what_the_next_version_made()
    {
        using var logs = new LogCollector();
        var provider = new FakeStorageProvider();
        provider.Versions.Database = new Version(1, 3);
        var migrator = new RecordingMigrator(provider.Events);
        var runner = Runner(provider, migrator, logs, Registration("Alpha", 1));

        await runner.RunAsync(Ct);
        provider.Events.ShouldBe(["lock default", "enter 1.2", "look default [wp_alpha]", "look Alpha", "unlock default"]);
        (provider.Versions.Database, await _gate.IsNewerAsync(Ct)).ShouldBe((new Version(1, 3), true));

        // The update of the other node stopped half way.
        migrator.Pending.Add("20260101_Second");
        var ex = await Should.ThrowAsync<StorageStartupException>(() => runner.RunAsync(Ct));
        (ex.Error.Code.Value, ex.ExitCode).ShouldBe((StorageErrors.DatabaseIncompleteCode, StorageStartupException.TempFail));
        ex.Error.Args["missing"].ShouldBe("Alpha/20260101_Second");
        provider.Missing.Add("wp_state.items");
        (await Should.ThrowAsync<StorageStartupException>(() => runner.RunAsync(Ct))).Error.Args["missing"].ShouldBe("wp_state.items");
        logs.WithEventId(1230).Count().ShouldBe(2);
    }

    private MigrationRunner Runner(FakeStorageProvider provider, IModuleMigrator migrator, params IModuleStorageRegistration[] registrations) =>
        Runner(provider, migrator, new LogCollector(), registrations);

    private MigrationRunner Runner(FakeStorageProvider provider, IModuleMigrator migrator, LogCollector logs,
        params IModuleStorageRegistration[] registrations) =>
        new(Holder(Settings(), true, provider), registrations, migrator, new StorageProgram(_node, "node-1", new Version(1, 2)), _gate, Logger<MigrationRunner>(logs));

    private static ModuleStorageRegistration<TestModuleContext> Registration(string module, int order) =>
        new ModuleStorageRegistration<TestModuleContext>(module, new Dictionary<string, Type> { ["postgres"] = typeof(TestModuleContext) }, order);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task STO_U_046_A_migration_runs_once_more_when_something_of_the_provider_was_in_its_way(bool inTheWay)
    {
        var provider = new FakeStorageProvider();
        var migrator = new RecordingMigrator(provider.Events) { FailOn = "Alpha" };
        provider.MakeWay = () =>
        {
            provider.Events.Add("make way");
            migrator.FailOn = null;
            return inTheWay;
        };

        var run = Runner(provider, migrator, Registration("Alpha", 1)).RunAsync(Ct);
        if (inTheWay)
        {
            await run;
        }
        else
        {
            (await Should.ThrowAsync<StorageStartupException>(() => run)).Error.Code.Value.ShouldBe(StorageErrors.MigrationFailedCode);
        }

        provider.Events.Where(e => e is "migrate Alpha" or "make way").ShouldBe(inTheWay ? ["migrate Alpha", "make way", "migrate Alpha"] : ["migrate Alpha", "make way"]);
    }

    private sealed class RecordingMigrator(List<string> events) : IModuleMigrator
    {
        public string? FailOn { get; set; }

        public List<string> Pending { get; } = [];

        public Task<IReadOnlyList<string>> PendingAsync(IModuleStorageRegistration registration, CancellationToken ct)
        {
            events.Add($"look {registration.Module}");
            return Task.FromResult<IReadOnlyList<string>>(Pending);
        }

        public Task<IReadOnlyList<string>> MigrateAsync(IModuleStorageRegistration registration, CancellationToken ct)
        {
            events.Add($"migrate {registration.Module}");
            return registration.Module == FailOn
                ? throw new ModuleMigrationException("20260101_Second", new InvalidOperationException("column already exists"))
                : Task.FromResult<IReadOnlyList<string>>(["20260101_Initial"]);
        }
    }
}
