using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Audit.Contracts;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Aggregation;
using Watchpoint.Health.Internal.Api;
using Watchpoint.Health.Internal.Capacity;
using Watchpoint.Health.Internal.History;
using Watchpoint.Health.Internal.Thresholds;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Text;
using Watchpoint.Testing.Live;
using Xunit;
using static Watchpoint.Health.Tests.Readings;

namespace Watchpoint.Health.Tests;

public sealed class ApiTests : IDisposable
{
    private static readonly HealthNode _node = new(Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001"), "node-a", ["front"]);
    private static readonly Guid _admin = Guid.CreateVersion7();

    // Volumes are in the item id as they are: a Linux mount point, a Windows drive, and characters that a URL escapes.
    private static readonly string[] _volumes = ["/", "/var/lib/data", "C:\\", "/mnt/a%2Fb ?#&"];

    private readonly SqliteHealthDb _db = new();
    private readonly RecordingAudit _audit = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("GET", "/api/v1/health", HealthPermissions.View)]
    [InlineData("GET", "/api/v1/health/history", HealthPermissions.View)]
    [InlineData("GET", "/api/v1/health/recommendations", HealthPermissions.View)]
    [InlineData("GET", "/api/v1/health/thresholds", HealthPermissions.ConfigureThresholds)]
    [InlineData("PUT", "/api/v1/health/thresholds", HealthPermissions.ConfigureThresholds)]
    [InlineData("POST", "/api/v1/health/log-replacements/{stream}/acknowledge", HealthPermissions.ConfigureThresholds)]
    [InlineData("POST", "/api/v1/health/bundles", HealthPermissions.ExportDiagnostics)]
    [InlineData("POST", "/api/v1/health/bundles/{id:guid}/confirm", HealthPermissions.ExportDiagnostics)]
    [InlineData("GET", "/api/v1/health/bundles/{id:guid}", HealthPermissions.ExportDiagnostics)]
    [InlineData("GET", "/api/v1/health/bundles/{id:guid}/download", HealthPermissions.ExportDiagnostics)]
    public void HLT_U_028_each_endpoint_requires_its_permission(string method, string route, string permission)
    {
        var app = WebApplication.CreateBuilder().Build();
        app.MapHealthEndpoints();
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().ToList();
        endpoints.Count.ShouldBe(10, "every health endpoint is listed in this theory");

        var endpoint = endpoints.Single(e => e.RoutePattern.RawText == route && e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains(method));
        endpoint.Metadata.GetMetadata<PermissionRequirement>().ShouldNotBeNull().Permission.Value.ShouldBe(permission);
    }

    [Fact]
    public async Task HLT_U_081_the_history_of_every_item_of_the_report_can_be_read()
    {
        var channel = new LocalHealthSnapshotChannel();
        using var aggregator = new ClusterHealthAggregator(channel, () => [_node]);
        var time = TestTime.CreateProvider(T0);
        var service = new HealthService(aggregator, new CapacityAdvisor(new HealthHistoryStore(_db), () => [_node], CapacityTable.Default, NullLogger<CapacityAdvisor>.Instance),
            new HealthHistoryStore(_db), time);
        string[] ids = [.. _volumes.Select(v => $"node.{_node.Id:N}.disk.{v}")];
        var collector = new Collector("node", HealthCategories.Node, () => [.. ids.Select(id => One(id, HealthMetrics.NodeDiskFree, 50m))]);
        using var monitor = new NodeHealthMonitor(_node, [collector], new ThresholdEvaluator(() => ThresholdSet.Defaults), channel, [], [], NullLogger<NodeHealthMonitor>.Instance);
        await monitor.RunOnceAsync(T0, Ct);
        service.Snapshot().Items.Select(i => i.Id).ShouldBe(ids, ignoreOrder: true);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(service);
        await using var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        app.Use((context, next) =>
        {
            context.Features.Set<ICurrentUser>(new Viewer());
            return next(context);
        });
        app.MapHealthEndpoints();
        await app.StartAsync(Ct);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        foreach (var id in ids)
        {
            using var answer = await http.GetAsync($"api/v1/health/history?item={Uri.EscapeDataString(id)}", Ct);
            answer.StatusCode.ShouldBe(HttpStatusCode.OK, id);
            using var body = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(Ct));
            body.RootElement.GetProperty("item").GetString().ShouldBe(id);
        }
    }

    [Fact]
    public async Task HLT_U_124_the_end_of_a_licence_that_is_weeks_away_is_told_to_who_manages_it_only()
    {
        HealthItem Licence(HealthStatus status, string id = "licence", string category = HealthCategories.Licence) =>
            new(id, category, Message.Of("health.label"), status, [], Message.Of("health.text"), null, T0);
        HealthSnapshot Snapshot(params HealthItem[] items) => new(T0, HealthStatus.Ok, [], items, []);
        var state = new HealthLiveState();
        state.Publish(Snapshot(Licence(HealthStatus.Ok), Licence(HealthStatus.Ok, "files", HealthCategories.Files)));
        static string[] Texts(IEnumerable<HealthItem> items) => [.. items.Where(i => i.Message is not null).Select(i => i.Id)];
        var (manages, other) = (new RecordingSink(), new RecordingSink());
        await using var first = (await new HealthTopic(state, null!).CreateAsync(new Viewer(), default, null, manages, Ct)).ShouldBeSuccess();
        await using var second = (await new HealthTopic(state, null!).CreateAsync(new Viewer(managesLicence: false), default, null, other, Ct)).ShouldBeSuccess();
        await first.StartAsync(Ct);
        await second.StartAsync(Ct);

        Texts(Read<HealthSnapshot>(manages.Snapshots.ShouldHaveSingleItem()).Items).ShouldBe(["licence", "files"]);
        Texts(Read<HealthSnapshot>(other.Snapshots.ShouldHaveSingleItem()).Items).ShouldBe(["files"]);

        // The last week is for everybody.
        state.Publish(Snapshot(Licence(HealthStatus.Warning)));
        await second.SettledAsync();
        Texts(Read<HealthDelta>(other.Deltas.ShouldHaveSingleItem().Item2).Changed).ShouldBe(["licence"]);

        // Announced again, by a licence with another end.
        state.Publish(Snapshot(Licence(HealthStatus.Ok)));
        await second.SettledAsync();
        Texts(Read<HealthDelta>(other.Deltas[^1].Item2).Changed).ShouldBeEmpty();
    }

    [Fact]
    public async Task HLT_U_028_live_topic_sends_the_snapshot_then_only_what_changed()
    {
        var channel = new LocalHealthSnapshotChannel();
        using var aggregator = new ClusterHealthAggregator(channel, () => [_node]);
        var time = TestTime.CreateProvider(T0);
        var service = new HealthService(aggregator, new CapacityAdvisor(new HealthHistoryStore(_db), () => [_node], CapacityTable.Default, NullLogger<CapacityAdvisor>.Instance),
            new HealthHistoryStore(_db), time);
        var state = new HealthLiveState();
        var topic = new HealthTopic(state, service);
        topic.Name.ShouldBe("health");
        topic.Permission.ShouldBe(PermissionCode.FromTrusted(HealthPermissions.View));

        var cpu = 10m;
        var disk = 50m;
        var collector = new Collector("node", HealthCategories.Node, () =>
            [One($"node.{_node.Id:N}.cpu", HealthMetrics.NodeCpu, cpu), One($"node.{_node.Id:N}.memory", HealthMetrics.NodeMemory, disk)]);
        using var monitor = new NodeHealthMonitor(_node, [collector], new ThresholdEvaluator(() => ThresholdSet.Defaults), channel, [], [], NullLogger<NodeHealthMonitor>.Instance);
        await monitor.RunOnceAsync(T0, Ct);
        state.Publish(service.Snapshot());

        var sink = new RecordingSink();
        var subscription = (await topic.CreateAsync(null!, default, null, sink, Ct)).ShouldBeSuccess();
        var outcome = await subscription.StartAsync(Ct);
        outcome.Sequence.ShouldBe(1);
        Read<HealthSnapshot>(sink.Snapshots.ShouldHaveSingleItem()).Items.Count.ShouldBe(2);

        // Unchanged: nothing sent.
        time.Advance(TimeSpan.FromSeconds(10));
        await monitor.RunOnceAsync(time.GetUtcNow(), Ct);
        state.Publish(service.Snapshot()).ShouldBeNull();
        await subscription.SettledAsync();
        sink.Deltas.ShouldBeEmpty();

        // CPU changes: one delta with that item only.
        cpu = 20m;
        time.Advance(TimeSpan.FromSeconds(10));
        await monitor.RunOnceAsync(time.GetUtcNow(), Ct);
        state.Publish(service.Snapshot());
        await subscription.SettledAsync();
        var (sequence, delta, key) = sink.Deltas.ShouldHaveSingleItem();
        sequence.ShouldBe(2);
        key.ShouldBe("health");
        var changed = Read<HealthDelta>(delta);
        changed.Changed.ShouldHaveSingleItem().Id.ShouldBe($"node.{_node.Id:N}.cpu");
        changed.Removed.ShouldBeEmpty();

        // A coalesced client gets the union, with later values winning and removals applied.
        var later = new HealthDelta(T0, HealthStatus.Ok, [], [], [$"node.{_node.Id:N}.cpu"], []);
        ((HealthDelta)changed.Merge(later)).ShouldSatisfyAllConditions(
            m => m.Changed.ShouldBeEmpty(),
            m => m.Removed.ShouldBe([$"node.{_node.Id:N}.cpu"]));

        await subscription.DisposeAsync();
        cpu = 30m;
        time.Advance(TimeSpan.FromSeconds(10));
        await monitor.RunOnceAsync(time.GetUtcNow(), Ct);
        state.Publish(service.Snapshot()).ShouldNotBeNull();
        sink.Deltas.Count.ShouldBe(1, "a disposed subscription receives nothing");
    }

    [Fact]
    public async Task HLT_U_028_thresholds_document_is_validated_versioned_and_audited()
    {
        var store = new HealthThresholdsStore(_db, _audit, TestTime.CreateProvider(T0));
        (await store.LoadAsync(Ct)).ShouldBe(new VersionedThresholds(HealthThresholds.Empty, 0));
        store.Current.Find(HealthMetrics.NodeCpu)!.Warning.ShouldBe(80);

        var cpu = new ThresholdRule(HealthMetrics.NodeCpu, ThresholdDirection.Above, 70, 90, TimeSpan.FromMinutes(5));
        (await store.SaveAsync(new HealthThresholds([cpu with { Warning = 95 }]), 0, _admin, "Admin", Ct)).ShouldFailWith(HealthErrors.ThresholdsInvalidCode);
        _audit.Records.ShouldBeEmpty();

        var saved = (await store.SaveAsync(new HealthThresholds([cpu]), 0, _admin, "Admin", Ct)).ShouldBeSuccess();
        saved.Version.ShouldBe(1);
        store.Current.Find(HealthMetrics.NodeCpu)!.Warning.ShouldBe(70);
        _audit.Records.ShouldHaveSingleItem().Action.ShouldBe(new AuditAction("health.thresholdsChanged"));

        (await store.SaveAsync(new HealthThresholds([]), 0, _admin, "Admin", Ct)).ShouldFailWith("common.version.conflict");

        var other = new HealthThresholdsStore(_db, _audit, TestTime.CreateProvider(T0));
        var loaded = await other.LoadAsync(Ct);
        loaded.Version.ShouldBe(1);
        loaded.Document.Rules.ShouldBe([cpu]);
        other.Current.Find(HealthMetrics.NodeCpu)!.Sustain.ShouldBe(TimeSpan.FromMinutes(5));

        // Written in the spelling of the API (#992); the one of before is read too.
        await using var db = _db.CreateDbContext();
        var row = db.Settings.AsTracking().Single();
        row.Value.ShouldContain("\"above\"", Case.Sensitive);
        row.Value = row.Value.Replace("above", "Above", StringComparison.Ordinal);
        await db.SaveChangesAsync(Ct);
        (await other.LoadAsync(Ct)).Document.Rules.ShouldBe([cpu]);
    }

    [Fact]
    public void HLT_U_028_thresholds_body_maps_to_the_document()
    {
        var body = new HealthEndpoints.ThresholdsBody([new HealthEndpoints.ThresholdDto(HealthMetrics.NodeCpu, "above", 70, 90, 300)]);
        body.ToDocument().ShouldBeSuccess().Rules.ShouldBe([new ThresholdRule(HealthMetrics.NodeCpu, ThresholdDirection.Above, 70, 90, TimeSpan.FromMinutes(5))]);

        var wrong = new HealthEndpoints.ThresholdsBody([new HealthEndpoints.ThresholdDto(HealthMetrics.NodeCpu, "sideways", 70, 90, 0)]);
        wrong.ToDocument().ShouldFailWith(HealthErrors.ThresholdsInvalidCode).FieldErrors.ShouldHaveSingleItem().Path.ShouldBe("/rules/0/direction");

        var dto = HealthEndpoints.ThresholdsDto.Of(HealthThresholds.Empty);
        dto.Defaults.ShouldContain(d => d.Metric == HealthMetrics.NodeCpu && d.Direction == "above" && d.Warning == 80 && d.SustainSeconds == 120);
        JsonSerializer.Serialize(dto, ApiJson.Options).ShouldContain("\"sustainSeconds\":120");
    }

    private static T Read<T>(object item) => JsonSerializer.Deserialize<T>(item.ShouldBeOfType<HealthLiveItem>().Json, ApiJson.Options)!;

    private sealed class RecordingSink : ILiveSink
    {
        public List<object> Snapshots { get; } = [];

        public List<(long Sequence, object Item, string? Key)> Deltas { get; } = [];

        public string SubscriptionId => "s1";

        public void Snapshot(long sequence, IReadOnlyList<object> items, bool last) => Snapshots.AddRange(items);

        public void Delta(long sequence, object item, string? coalesceKey) => Deltas.Add((sequence, item, coalesceKey));

        public void Resync(string reason)
        {
        }
    }

    private sealed class RecordingAudit : IAuditSink
    {
        public List<AuditRecord> Records { get; } = [];

        public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
        {
            Records.Add(record);
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task HLT_U_093_acknowledging_a_replaced_event_log_is_audited()
    {
        var source = new ReplacedSource();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IEventLogHealthSource>(source);
        builder.Services.AddSingleton<IAuditSink>(_audit);
        builder.Services.AddSingleton<IUserDirectory>(new NoUsers());
        builder.Services.AddSingleton(new HealthHistoryStore(_db));
        await using var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        app.Use((context, next) =>
        {
            context.Features.Set<ICurrentUser>(new Viewer());
            return next(context);
        });
        app.MapHealthEndpoints();
        await app.StartAsync(Ct);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        async Task<HttpStatusCode> AcknowledgeAsync(int generation)
        {
            using var body = new StringContent($$"""{"generation":{{generation}}}""", System.Text.Encoding.UTF8, "application/json");
            using var answer = await http.PostAsync("api/v1/health/log-replacements/WP_LOG/acknowledge", body, Ct);
            return answer.StatusCode;
        }

        (await AcknowledgeAsync(2)).ShouldBe(HttpStatusCode.NotFound);
        _audit.Records.ShouldBeEmpty();

        (await AcknowledgeAsync(1)).ShouldBe(HttpStatusCode.NoContent);

        var record = _audit.Records.ShouldHaveSingleItem();
        record.Action.Value.ShouldBe("health.eventLogLossAcknowledged");
        record.Actor.ShouldBe(AuditActor.User(_admin, _admin.ToString()));
        record.Objects.ShouldHaveSingleItem().Label.ShouldBe("WP_LOG");
        record.Details!.Value.GetProperty("generation").GetInt32().ShouldBe(1);
        source.By.ShouldBe(_admin.ToString());
    }

    private sealed class ReplacedSource : IEventLogHealthSource
    {
        public string? By { get; private set; }

        public ValueTask<EventLogSample?> SampleAsync(CancellationToken ct) => ValueTask.FromResult<EventLogSample?>(null);

        public Task<bool> AcknowledgeReplacedAsync(string stream, int generation, string by, CancellationToken ct)
        {
            By = generation == 1 ? by : By;
            return Task.FromResult(generation == 1);
        }
    }

    private sealed class NoUsers : IUserDirectory
    {
#pragma warning disable CS0067 // never raised
        public event EventHandler<UserChangedEventArgs>? Changed;
#pragma warning restore CS0067

        public Result<User> Get(UserId id) => Error.NotFound("identity.user.not_found", ("id", id));

        public Result<User> FindByLogin(string login) => Error.NotFound("identity.user.not_found", ("login", login));

        public Page<User> Query(UserQuery query, PageRequest page) => new([], null);

        public Task<Result<UserId>> CreateAsync(NewUser user, string? initialPassword, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> UpdateAsync(UserId id, UserUpdate update, long expectedVersion, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> DeleteAsync(UserId id, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> SetPasswordAsync(UserId id, string newPassword, bool mustChange, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> ChangeOwnPasswordAsync(UserId id, string currentPassword, string newPassword, SessionId? currentSession, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Viewer(bool managesLicence = true) : ICurrentUser
    {
        public bool IsAuthenticated => true;

        public UserId UserId => UserId.From(_admin);

        public SessionId SessionId => default;

        public Identity.Contracts.ClientKind ClientKind => Identity.Contracts.ClientKind.Desktop;

        public bool IsAdministrator => true;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(managesLicence || permission.Value != "config.licence");

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) =>
            ValueTask.FromResult<IVisibleScope>(EverythingScope.Instance);
    }
}
