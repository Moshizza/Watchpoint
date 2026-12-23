using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.History.Internal.Configuration;
using Watchpoint.History.Internal.Policies;
using Watchpoint.History.Internal.Retention;
using Watchpoint.History.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Storage.Contracts;
using Xunit;

namespace Watchpoint.History.Tests;

/// <summary>The <c>history.*</c> configuration documents and their applier (spec CFG §4, T3.02b2), on SQLite.</summary>
[Trait("layer", "U")]
[Trait("spec", "CFG")]
public sealed class HistoryConfigTests : IDisposable
{
    private static readonly Guid _first = Guid.Parse("0a000000-0000-7000-8000-000000000001");
    private static readonly Guid _second = Guid.Parse("0a000000-0000-7000-8000-000000000002");

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly HistoryConfigStore _store;
    private readonly HistoryConfigDocuments _documents;
    private readonly HistoryConfigSignal _signal = new();
    private readonly HistoryConfigApplier _applier;

    public HistoryConfigTests()
    {
        _connection.Open();
        _store = new HistoryConfigStore(new Contexts(_connection, TestTime.CreateProvider()));
        _documents = new HistoryConfigDocuments(_store);
        _applier = new HistoryConfigApplier(_documents, _store, _signal);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CFG_U_084_The_settings_document_shows_the_retention_in_force()
    {
        var live = (await _documents.LoadAsync(HistoryDocuments.SettingsType, HistoryDocuments.SettingsId, Ct))!;

        live.Version.ShouldBe(0);
        live.Content.GetProperty("retentionDays").GetProperty("events").GetInt32().ShouldBe(365);
        live.Content.GetProperty("retentionDays").GetProperty("alarms").GetInt32().ShouldBe(1095);
        (await _documents.LoadAsync(HistoryDocuments.SettingsType, _first, Ct)).ShouldBeNull("there is one settings document");

        (await ValidateAsync(Settings())).ShouldBeEmpty();
        // Keeping less deletes history for good: a warning per category; keeping more says nothing.
        var warning = (await _documents.ValidateAsync(Settings(events: 100), new View(), Ct)).Single();
        warning.Severity.ShouldBe(ProblemSeverity.Warning);
        (warning.Path, warning.Code).ShouldBe(("/retentionDays/events", HistoryErrors.RetentionShortenedCode));
        warning.Args.ShouldSatisfyAllConditions(a => a["category"].ShouldBe("events"), a => a["currentDays"].ShouldBe(365), a => a["newDays"].ShouldBe(100));
        (await ValidateAsync(Settings(events: 400))).ShouldBeEmpty();

        (await ValidateAsync(Settings(events: 3))).ShouldContain(("/retentionDays/events", HistoryErrors.InvalidRetentionCode));
        (await ValidateAsync(Settings(events: 30, personal: 60))).ShouldBe([("/retentionDays/personalFields", HistoryErrors.InvalidRetentionCode)]);
        (await ValidateAsync(Entry(HistoryDocuments.SettingsType, HistoryDocuments.SettingsId, EntryOperation.Update, """{"retentionDays":{"events":"x"}}""")))
            .ShouldContain(("/retentionDays/alarms", "common.value.required"));
        (await ValidateAsync(Settings() with { Operation = EntryOperation.Delete, Content = null })).Single().Code.ShouldBe(ConfigurationErrors.PublishNotSupported);
        (await ValidateAsync(Entry(HistoryDocuments.SettingsType, _first, EntryOperation.Create, "{}"))).Single().Code.ShouldBe(ConfigurationErrors.PublishNotSupported);
    }

    [Theory]
    [InlineData("""{"scope":"device","path":"a.b","mode":"none"}""", "/deviceId", "common.value.required")]
    [InlineData("""{"scope":"type","typeId":"ac.door","deviceId":"0a000000-0000-7000-8000-000000000001","path":"a.b","mode":"none"}""", "/deviceId", "common.value.not_allowed")]
    [InlineData("""{"scope":"type","typeId":"ac.door","path":"a.b","mode":"deadband"}""", "/threshold", "common.value.required")]
    [InlineData("""{"scope":"type","typeId":"ac.door","path":"a.b","mode":"periodic"}""", "/interval", "common.value.required")]
    [InlineData("""{"scope":"type","typeId":"ac.door","path":"a.b","mode":"periodic","interval":"PT0S"}""", "/interval", "common.value.invalid_format")]
    [InlineData("""{"scope":"type","typeId":"ac.door","path":"a.b","mode":"periodic","interval":"1 minute"}""", "/interval", "common.value.invalid_format")]
    public async Task CFG_U_085_Policy_override_rules_are_problems_at_the_value(string json, string path, string code) =>
        (await ValidateAsync(Override(_first, EntryOperation.Create, json))).ShouldBe([(path, code)]);

    [Fact]
    public async Task CFG_U_085_There_is_one_policy_per_target()
    {
        await PublishAsync(Override(_first, EntryOperation.Create, Deadband("temperature.value", 2)));
        var twice = Override(_second, EntryOperation.Create, Deadband("temperature.value", 5));
        var held = new ConfigObjectRef(HistoryDocuments.OverrideType, _first);

        (await ValidateAsync(twice, new View { [held] = new(DraftObjectSource.Live, null, 1) })).ShouldBe([("/path", "common.value.duplicate")]);
        (await ValidateAsync(twice, new View { [held] = new(DraftObjectSource.Deleted, null, 1) })).ShouldBeEmpty();
        (await ValidateAsync(twice, new View { [held] = new(DraftObjectSource.Draft, new ConfigDocument(held, 2, Json(Deadband("humidity.value", 2))), 1) })).ShouldBeEmpty();
        (await RefusedAsync(twice)).ShouldBe("common.value.duplicate");
    }

    [Fact]
    public async Task CFG_U_086_Entries_are_written_in_the_transaction_with_their_versions()
    {
        var applied = await PublishAsync(
            Override(_first, EntryOperation.Create, Deadband("temperature.value", 2)),
            Override(_second, EntryOperation.Create, """{"scope":"type","typeId":"ac.door","path":"pressure.value","mode":"periodic","interval":"PT5M"}"""),
            Settings(events: 100, personal: 30));

        applied.Select(a => a.NewVersion).ShouldBe([1L, 1L, 1L]);
        applied[2].Before!.Value.GetProperty("retentionDays").GetProperty("events").GetInt32().ShouldBe(365);
        (await _store.GetRetentionAsync(Ct)).Days["events"].ShouldBe(100);
        var periodic = (await _documents.LoadAsync(HistoryDocuments.OverrideType, _second, Ct))!;
        periodic.Content.GetProperty("interval").GetString().ShouldBe("PT5M");
        periodic.Content.GetProperty("mode").GetString().ShouldBe("periodic");

        // Two overrides exchange their targets in one publish.
        await PublishAsync(Override(_first, EntryOperation.Update, Deadband("pressure.value", 2), 1), Override(_second, EntryOperation.Update, Deadband("temperature.value", 3), 1));
        (await _store.GetOverridesAsync(Ct)).Select(o => (o.Id, o.Path, o.Version)).ShouldBe([(_first, "pressure.value", 2L), (_second, "temperature.value", 2L)]);

        // Rolled back: nothing is left and nothing is announced.
        _signal.TakePolicies();
        var context = Context();
        await using (var transaction = await _connection.BeginTransactionAsync(Ct))
        {
            (await _applier.PrepareApplyAsync([Override(_first, EntryOperation.Delete, null, 2), Settings(events: 10, personal: 5, baseVersion: 1)], _connection, transaction, context, Ct)).IsSuccess.ShouldBeTrue();
            await _applier.AbortApplyAsync(context, Ct);
            await transaction.RollbackAsync(Ct);
        }

        await _applier.CompleteApplyAsync([], context, Ct);
        _signal.TakePolicies().ShouldBeFalse();
        (await _store.GetOverridesAsync(Ct)).Count.ShouldBe(2);
        (await _store.GetRetentionAsync(Ct)).ShouldSatisfyAllConditions(r => r.Days["events"].ShouldBe(100), r => r.Version.ShouldBe(1));

        (await RefusedAsync(Override(_first, EntryOperation.Create, Deadband("a.b", 1)))).ShouldBe(ConfigurationErrors.EntryInvalid);
        (await RefusedAsync(Override(Guid.CreateVersion7(), EntryOperation.Delete, null, 1))).ShouldBe(ConfigurationErrors.EntryInvalid);
        (await PublishAsync(Override(_first, EntryOperation.Delete, null, 2))).Single().After.ShouldBeNull();
        (await _store.GetOverridesAsync(Ct)).Single().Id.ShouldBe(_second);
    }

    [Fact]
    public async Task CFG_U_086_A_row_that_changed_meanwhile_stops_the_write()
    {
        await PublishAsync(Override(_first, EntryOperation.Create, Deadband("temperature.value", 2)));

        await using var transaction = await _connection.BeginTransactionAsync(Ct);
        var conflict = await Should.ThrowAsync<StorageException>(() => _store.WriteAsync(new HistoryConfigWrite([], [(_first, 7)], null), _connection, transaction, Ct));

        conflict.Error.Code.Value.ShouldBe("storage.concurrency.conflict");
    }

    [Fact]
    public async Task CFG_U_087_A_publish_is_in_force_without_waiting_for_the_next_refresh()
    {
        using var h = new HistoryHarness();
        var policies = new PolicyResolver(h.Catalog, h.Store, h.Settings, h.Time, _signal);
        await policies.RefreshAsync(Ct);
        policies.Resolve(HistoryHarness.Door, HistoryHarness.DoorType, "temperature.value").Mode.ShouldBe(HistoryMode.EveryChange);

        h.Store.Overrides.Add(new HistoryPolicyOverrideRow("device", HistoryHarness.Door.ToString(), "temperature.value", """{"mode":"none"}"""));
        await policies.RefreshAsync(Ct);
        policies.Resolve(HistoryHarness.Door, HistoryHarness.DoorType, "temperature.value").Mode.ShouldBe(HistoryMode.EveryChange, "cached for a minute");
        await _applier.ReloadAsync([new ConfigObjectRef(HistoryDocuments.OverrideType, _first)], Ct);
        await policies.RefreshAsync(Ct);
        policies.Resolve(HistoryHarness.Door, HistoryHarness.DoorType, "temperature.value").Mode.ShouldBe(HistoryMode.None);

        // Retention: a pass at the start, one for the change, and one a day later.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var retention = new RetentionManager(h.Store, h.Settings, h.Time, h.Metrics, NullLogger<RetentionManager>.Instance, _signal);
        var loop = retention.RunAsync(stop.Token);
        await PassesAsync(h, 1);
        await _applier.ReloadAsync([new ConfigObjectRef(HistoryDocuments.SettingsType, HistoryDocuments.SettingsId)], Ct);
        await PassesAsync(h, 2);
        h.Time.Advance(h.Settings.RetentionInterval);
        await PassesAsync(h, 3);
        await _applier.ReloadAsync([new ConfigObjectRef(HistoryDocuments.SettingsType, HistoryDocuments.SettingsId)], Ct);
        await PassesAsync(h, 4);
        await stop.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task HIS_U_056_A_failed_retention_pass_is_retried_with_backoff_not_at_the_next_interval()
    {
        using var h = new HistoryHarness();
        var failures = 3;
        h.Store.RetentionResult = (_, _) => failures-- > 0
            ? throw new InvalidOperationException("tuple concurrently deleted")
            : new HistoryRetentionResult(new Dictionary<string, int>(StringComparer.Ordinal));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var loop = new RetentionManager(h.Store, h.Settings, h.Time, h.Metrics, NullLogger<RetentionManager>.Instance, _signal).RunAsync(stop.Token);

        var start = h.Time.GetUtcNow();
        while (h.Store.RetentionCalls.Count < 4 && h.Time.GetUtcNow() - start < TimeSpan.FromHours(1))
        {
            h.Time.Advance(h.Settings.RetryDelayMin);
            await Task.Delay(TimeSpan.FromMilliseconds(5), TimeProvider.System, Ct);
        }

        h.Store.RetentionCalls.Count.ShouldBe(4);

        // Once a pass succeeded, the next one is a full interval away.
        h.Time.Advance(TimeSpan.FromHours(1));
        await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, Ct);
        h.Store.RetentionCalls.Count.ShouldBe(4);
        await stop.CancelAsync();
        await loop;
    }

    public void Dispose()
    {
        _signal.Dispose();
        _connection.Dispose();
    }

    private static async Task PassesAsync(HistoryHarness h, int count)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (h.Store.RetentionCalls.Count < count)
        {
            timeout.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }

        h.Store.RetentionCalls.Count.ShouldBe(count);
    }

    private static ConfigApplyContext Context() => new(UserId.New(), ChangeSetId.New(), 1, null);

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static string Deadband(string path, int threshold) =>
        $$"""{"scope":"type","typeId":"ac.door","path":"{{path}}","mode":"deadband","kind":"absolute","threshold":{{threshold}}}""";

    private static DraftEntry Settings(int events = 365, int personal = 90, long baseVersion = 0) => Entry(HistoryDocuments.SettingsType, HistoryDocuments.SettingsId, EntryOperation.Update,
        $$$"""{"retentionDays":{"events":{{{events}}},"alarms":1095,"commands":365,"propertyChanges":90,"aggregates":1095,"personalFields":{{{personal}}}}}""", baseVersion);

    private static DraftEntry Override(Guid id, EntryOperation operation, string? json, long? baseVersion = null) => Entry(HistoryDocuments.OverrideType, id, operation, json, baseVersion);

    private static DraftEntry Entry(string type, Guid id, EntryOperation operation, string? json, long? baseVersion = null) =>
        new(Guid.CreateVersion7(), new ConfigObjectRef(type, id), operation, baseVersion, json is null ? null : Json(json), default);

    private async Task<IReadOnlyList<(string? Path, string Code)>> ValidateAsync(DraftEntry entry, View? view = null) =>
        [.. (await _documents.ValidateAsync(entry, view ?? [], Ct)).Select(p => (p.Path, p.Code))];

    private async Task<IReadOnlyList<AppliedEntry>> PublishAsync(params DraftEntry[] entries)
    {
        var context = Context();
        await using var transaction = await _connection.BeginTransactionAsync(Ct);
        var result = await _applier.PrepareApplyAsync(entries, _connection, transaction, context, Ct);
        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value);
        await transaction.CommitAsync(Ct);
        await _applier.CompleteApplyAsync(result.Value, context, Ct);
        return result.Value;
    }

    private async Task<string> RefusedAsync(params DraftEntry[] entries)
    {
        await using var transaction = await _connection.BeginTransactionAsync(Ct);
        var result = await _applier.PrepareApplyAsync(entries, _connection, transaction, Context(), Ct);
        result.IsSuccess.ShouldBeFalse();
        return result.Error.Code.Value;
    }

    private sealed class View : Dictionary<ConfigObjectRef, DraftObjectState>, IDraftView
    {
        public ValueTask<DraftObjectState> GetAsync(ConfigObjectRef reference, CancellationToken ct) =>
            ValueTask.FromResult(TryGetValue(reference, out var state) ? state : new DraftObjectState(DraftObjectSource.Missing, null, null));
    }

    private sealed class Contexts : IDbContextFactory<HistoryConfigDbContext>
    {
        private readonly DbContextOptions _options;
        private readonly StorageContextInfo _info;

        public Contexts(SqliteConnection connection, TimeProvider time)
        {
            _options = new DbContextOptionsBuilder().UseSqlite(connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options;
            _info = new StorageContextInfo(HistoryConfigDbContext.ModuleName, StorageNaming.TablePrefixes, time);
            using var db = CreateDbContext();
            db.Database.EnsureCreated();
        }

        public HistoryConfigDbContext CreateDbContext() => new(_options, _info);
    }
}
