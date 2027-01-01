using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Events.Contracts;
using Watchpoint.Events.Internal;
using Watchpoint.Events.Internal.Export;
using Watchpoint.Events.Internal.Live;
using Watchpoint.History.Internal;
using Watchpoint.Identity.Contracts;
using Watchpoint.IntegrationTests.History;
using Watchpoint.IntegrationTests.Pipeline;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Testing.Async;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Testing.Containers;
using Xunit;
using EventCategory = Watchpoint.History.Contracts.EventCategory;
using EventQuery = Watchpoint.Events.Contracts.EventQuery;
using JournalEvent = Watchpoint.Events.Contracts.JournalEvent;

namespace Watchpoint.IntegrationTests.Events;

/// <summary>The event journal on real PostgreSQL and NATS: history, health derivation, live feed, export and notes (spec EVT §11, T2.05).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "I")]
[Trait("spec", "EVT")]
public sealed class EventsIntegrationTests(PostgresContainerFixture postgres, NatsContainerFixture nats) : IAsyncDisposable
{
    private readonly List<IAsyncDisposable> _owned = [];
    private readonly CancellationTokenSource _stop = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TimeSpan Wait => TestTimeouts.Container;

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        foreach (var owned in Enumerable.Reverse(_owned))
        {
            await owned.DisposeAsync();
        }

        _stop.Dispose();
    }

    private static DateTimeOffset Now()
    {
        var now = TimeProvider.System.GetUtcNow();
        return new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
    }

    private sealed class Sources(Dictionary<DeviceId, ResolvedSource> devices) : IEventSourceResolver
    {
        public ResolvedSource? ForDevice(DeviceId device) => devices.GetValueOrDefault(device);

        public ResolvedSource? ForServer(ServerId server) => null;
    }

    private sealed class NoCatalog : ITypeCatalog
    {
        public long Revision => 1;

        public event EventHandler<CatalogChangedEventArgs>? Changed
        {
            add { }
            remove { }
        }

        public Watchpoint.Kernel.Results.Result<DeviceTypeDefinition> Get(TypeRef type) => Watchpoint.Kernel.Results.Error.Create(Watchpoint.Kernel.Results.ErrorKind.NotFound, "model.type.not_found");

        public Watchpoint.Kernel.Results.Result<DeviceTypeDefinition> GetLatest(TypeId id, int major) => throw new NotSupportedException();

        public IReadOnlyList<DeviceTypeDefinition> List(TypeQuery query) => [];

        public Watchpoint.Kernel.Results.Result<CapabilityDefinition> GetCapability(CapabilityId id, Watchpoint.Model.Documents.SemVersion version) => throw new NotSupportedException();

        public Task<Watchpoint.Kernel.Results.Result<CatalogChange>> RegisterPackageAsync(
            PackageId package, Watchpoint.Model.Documents.SemVersion packageVersion, PackageTypeDocuments documents, CancellationToken ct) => throw new NotSupportedException();

        public Task<Watchpoint.Kernel.Results.Result> UnregisterPackageAsync(PackageId package, Watchpoint.Model.Documents.SemVersion packageVersion, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class Rig
    {
        public required HistoryNode History { get; init; }

        public required EventJournal Journal { get; init; }

        public required EventsTopic Topic { get; init; }

        public required RecordProjector Projector { get; init; }

        public required DeviceId Door { get; init; }

        public required SystemEventPublisher Publisher { get; init; }

        public required SystemEventCatalogue Catalogue { get; init; }

        public PipelineNode Pipeline => History.Pipeline;
    }

    private static SystemEventCatalogue Catalogue()
    {
        var catalogue = new SystemEventCatalogue();
        catalogue.Register(SystemEventDefinition.Create("test.live", Severity.Warning, []));
        return catalogue;
    }

    /// <summary>The live feed of the system stream on a node of its own; <c>Received</c> is what an open journal there gets.</summary>
    private async Task<(PipelineNode Pipeline, ConcurrentQueue<Guid> Received)> StartFeederAsync(PipelineOptions options)
    {
        var pipeline = await PipelineNode.StartAsync(nats.Url, options, Ct);
        _owned.Add(pipeline);
        HistoryJson.RegisterKinds(pipeline.Registry);
        var topic = new EventsTopic(null!, TimeProvider.System);
        var subscription = topic.Subscribe(new EventFilter());
        var received = new ConcurrentQueue<Guid>();
        _ = Task.Run(async () =>
        {
            await foreach (var e in subscription.Channel.Reader.ReadAllAsync(_stop.Token))
            {
                received.Enqueue(e.Id);
            }
        }, CancellationToken.None);
        var feeder = new SystemStreamFeeder(
            pipeline.Consumers, pipeline.Registry, new RecordProjector(pipeline.Registry, new Sources([]), new PersonalData(new NoCatalog())), topic, TimeProvider.System, pipeline.Services.GetRequiredService<ILogger<SystemStreamFeeder>>());
        await feeder.StartAsync(Ct);
        _owned.Add(new Stop(feeder));
        return (pipeline, received);
    }

    private sealed class Stop(SystemStreamFeeder feeder) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await feeder.StopAsync(CancellationToken.None);
            feeder.Dispose();
        }
    }

    private async Task<Rig> StartAsync(string name)
    {
        await postgres.StartAsync(Ct);
        await nats.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync(name, Ct);
        _owned.Add(db);
        var pipeline = await PipelineNode.StartAsync(nats.Url, PipelineNode.OptionsFor(nats.CreateScope(name)), Ct);
        _owned.Add(pipeline);
        var history = await HistoryNode.CreateAsync(db, pipeline);
        _owned.Add(history);
        var door = history.AddDevice(3, name: "Main door");
        await history.StartServiceAsync(ct: Ct);
        await history.Store.EnsureSchemaAsync(Now(), Ct);

        var sources = new Dictionary<DeviceId, ResolvedSource>
        {
            [door] = new(
                new EventSource(door.Value, false, "Main door", "ac.door", null, ["Site", "Floor"], null, ["entrance"]), HistoryNode.DoorType),
        };
        var projector = new RecordProjector(pipeline.Registry, new Sources(sources), new PersonalData(new NoCatalog()));
        var topic = new EventsTopic(new EventJournal(history.Queries, new OperatorNotes(pipeline.Writer, pipeline.Registry, TimeProvider.System)), TimeProvider.System);
        var catalogue = new SystemEventCatalogue();
        InitialCatalogue.Register(catalogue);
        return new Rig
        {
            History = history,
            Journal = new EventJournal(history.Queries, new OperatorNotes(pipeline.Writer, pipeline.Registry, TimeProvider.System)),
            Topic = topic,
            Projector = projector,
            Door = door,
            Catalogue = catalogue,
            Publisher = new SystemEventPublisher(catalogue, pipeline.Writer, pipeline.Registry, TimeProvider.System),
        };
    }

    /// <summary>Feeds the topic from the device log like the partition subscriber does in the host.</summary>
    private void StartLiveFeed(Rig rig, string name)
    {
        var consumer = rig.Pipeline.Consumers.CreateDurable(name, LogStream.Log, ["event", "sysevent", "operator.note"], new LogConsumerOptions(100, TimeSpan.FromMilliseconds(100)));
        _owned.Add(consumer);
        _ = Task.Run(async () =>
        {
            await foreach (var batch in consumer.ReadBatchesAsync(_stop.Token))
            {
                foreach (var record in batch.Records)
                {
                    if (rig.Projector.Project(record) is { } e)
                    {
                        rig.Topic.Publish(e);
                    }
                }

                await batch.AckAsync(_stop.Token);
            }
        }, CancellationToken.None);
    }

    private static EventQuery Window(DateTimeOffset around) =>
        new(around.AddHours(-1), around.AddHours(1)) { CanViewSystemEvents = true, PersonalDataOf = Watchpoint.Api.Contracts.EverythingScope.Instance };

    private static LogEnvelope Device(Rig rig, string kind, object body, DateTimeOffset? ts = null) => new(
        Guid.CreateVersion7(), kind, ts ?? Now(), null, Partitioning.Of(rig.Door), rig.Door, null, new RecordOrigin(RecordOriginType.Connection, Guid.CreateVersion7()),
        RecordCorrelation.None, JsonBody(rig, kind, body));

    private static System.Text.Json.JsonElement JsonBody(Rig rig, string kind, object body) => body switch
    {
        EventRecordBody e => rig.Pipeline.Registry.SerializeBody(kind, e),
        HealthRecordBody h => rig.Pipeline.Registry.SerializeBody(kind, h),
        _ => throw new ArgumentException("Unsupported body", nameof(body)),
    };

    private static async Task<List<JournalEvent>> WaitForAsync(Rig rig, EventQuery query, Func<List<JournalEvent>, bool> done)
    {
        var deadline = TimeProvider.System.GetUtcNow() + Wait;
        List<JournalEvent> items = [];
        while (TimeProvider.System.GetUtcNow() < deadline)
        {
            string? cursor = null;
            items = [];
            do
            {
                var page = await rig.Journal.QueryAsync(query, new PageRequest(PageRequest.MaxLimit, cursor), Ct);
                if (!page.IsSuccess)
                {
                    break;
                }

                items.AddRange(page.Value.Items);
                cursor = page.Value.NextCursor;
            }
            while (cursor is not null);

            if (done(items))
            {
                return items;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, Ct);
        }

        return items;
    }

    [Fact]
    public async Task EVT_I_009_Every_node_gets_a_system_event_in_its_live_journal()
    {
        await nats.StartAsync(Ct);
        var options = PipelineNode.OptionsFor(nats.CreateScope("live-nodes"));
        var a = await StartFeederAsync(options);
        var b = await StartFeederAsync(options);
        var publisher = new SystemEventPublisher(Catalogue(), a.Pipeline.Writer, a.Pipeline.Registry, TimeProvider.System);
        var sent = new List<Guid>();
        async Task PublishAsync()
        {
            var before = await a.Pipeline.Reader.ReadGlobalAsync(LogStream.Sys, 1, Ct).CountAsync(Ct);
            await publisher.PublishAsync("test.live", new Dictionary<string, WpValue>(), null, RecordOrigin.System, Ct);
            sent.Add((await a.Pipeline.Reader.ReadGlobalAsync(LogStream.Sys, 1, Ct).ToListAsync(Ct))[before].Envelope.Id);
        }

        // A node follows from the moment it started, so the first events may be too early for it.
        // So another one is published until each node has shown one.
        var deadline = TimeProvider.System.GetUtcNow() + Wait;
        while (a.Received.IsEmpty || b.Received.IsEmpty)
        {
            TimeProvider.System.GetUtcNow().ShouldBeLessThan(deadline, "a node shows the event");
            await PublishAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, Ct);
        }

        sent.Clear();
        for (var i = 0; i < 5; i++)
        {
            await PublishAsync();
        }

        await Eventually.UntilAsync(() => sent.TrueForAll(a.Received.Contains) && sent.TrueForAll(b.Received.Contains), Wait, "both nodes show every event", ct: Ct);
        a.Received.ShouldBeUnique();
        b.Received.ShouldBeUnique();
    }

    [Fact]
    public async Task EVT_I_001_Device_events_appear_in_the_live_topic_and_in_history()
    {
        var rig = await StartAsync(nameof(EVT_I_001_Device_events_appear_in_the_live_topic_and_in_history));
        StartLiveFeed(rig, "evt-live-1");
        using var subscription = rig.Topic.Subscribe(new EventFilter(Kinds: ["doorPosition.*"]));
        var body = new EventRecordBody("doorPosition.forced", new Dictionary<string, WpValue> { ["n"] = WpValue.Int(1) }, Severity.Alarm);

        await rig.Pipeline.Writer.AppendAsync([Device(rig, RecordKinds.Event, body)], Ct);

        var live = await subscription.Channel.Reader.ReadAsync(Ct).AsTask().WaitAsync(Wait, Ct);
        live.Kind.ShouldBe("doorPosition.forced");
        live.Source!.DisplayName.ShouldBe("Main door");
        var stored = await WaitForAsync(rig, Window(Now()), items => items.Any(e => e.Kind == "doorPosition.forced"));
        stored.ShouldContain(e => e.Kind == "doorPosition.forced" && e.Id == live.Id);
    }

    [Fact]
    public async Task EVT_I_002_Health_events_are_derived_end_to_end_when_a_device_goes_offline()
    {
        var rig = await StartAsync(nameof(EVT_I_002_Health_events_are_derived_end_to_end_when_a_device_goes_offline));
        var deriver = new HealthEventDeriver(rig.Pipeline.Registry, new NeverUnavailable(), new NoStates());
        var offline = Device(rig, RecordKinds.Health, new HealthRecordBody(Connectivity.Offline, [], "timeout"));
        List<LogEnvelope> derived = [];

        deriver.Process(offline.P, [new LogRecord(1, offline)], derived.Add);
        await rig.Pipeline.Writer.AppendAsync([offline, .. derived], Ct);

        var items = await WaitForAsync(rig, Window(Now()), list => list.Any(e => e.Kind == "health.wentOffline"));
        var e = items.Single(x => x.Kind == "health.wentOffline");
        e.Category.ShouldBe(EventCategory.Health);
        e.Severity.ShouldBe(Severity.Offline);
        e.Payload["reason"].AsString().ShouldBe("timeout");
    }

    private sealed class NeverUnavailable : IServerAvailability
    {
        public bool? IsServerUnavailable(Guid entity) => false;
    }

    private sealed class NoStates : Watchpoint.State.Contracts.IPartitionStates
    {
        public IEnumerable<Watchpoint.State.Contracts.DeviceState> OfPartition(int partition) => [];
    }

    [Fact]
    public async Task EVT_I_003_Journal_query_pages_with_a_cursor_over_10000_events()
    {
        var rig = await StartAsync(nameof(EVT_I_003_Journal_query_pages_with_a_cursor_over_10000_events));
        var start = Now();
        for (var batch = 0; batch < 20; batch++)
        {
            var records = Enumerable.Range(0, 500).Select(i => Device(
                rig, RecordKinds.Event,
                new EventRecordBody("doorPosition.forced", new Dictionary<string, WpValue> { ["n"] = WpValue.Int(batch * 500 + i) }, Severity.Warning),
                start.AddMilliseconds(batch * 500 + i))).ToList();
            await rig.Pipeline.Writer.AppendAsync(records, Ct);
        }

        var items = await WaitForAsync(rig, Window(start) with { Descending = true, Kinds = ["doorPosition.forced"] }, list => list.Count >= 10_000);

        items.Count.ShouldBe(10_000);
        items.Select(e => e.Id).Distinct().Count().ShouldBe(10_000);
        items.Select(e => e.ReceivedTime).ShouldBe(items.Select(e => e.ReceivedTime).OrderDescending());
    }

    [Fact]
    public async Task EVT_I_004_Csv_export_has_the_journal_content_and_masks_personal_data()
    {
        var rig = await StartAsync(nameof(EVT_I_004_Csv_export_has_the_journal_content_and_masks_personal_data));
        await PublishPersonalAsync(rig);
        var query = Window(Now()) with { PersonalDataOf = null };
        await WaitForAsync(rig, query, list => list.Any(e => e.Kind == "identity.signInFailed"));
        using var stream = new MemoryStream();

        var rows = await new EventExporter(rig.Journal).ExportAsync(query, ExportFormat.Csv, stream, "en", Ct);

        rows.Value.ShouldBeGreaterThanOrEqualTo(1);
        var text = Encoding.UTF8.GetString(stream.ToArray());
        text.ShouldContain("identity.signInFailed");
        text.ShouldContain("•••");
        text.ShouldNotContain("ana.lopez");
    }

    private static async Task PublishPersonalAsync(Rig rig) =>
        await rig.Publisher.PublishAsync(
            "identity.signInFailed", new Dictionary<string, WpValue> { ["user"] = WpValue.String("ana.lopez") }, null, RecordOrigin.System, Ct);

    [Fact]
    public async Task EVT_I_005_Xlsx_export_opens_with_ClosedXML()
    {
        var rig = await StartAsync(nameof(EVT_I_005_Xlsx_export_opens_with_ClosedXML));
        await PublishPersonalAsync(rig);
        var query = Window(Now());
        await WaitForAsync(rig, query, list => list.Count >= 1);
        using var stream = new MemoryStream();

        (await new EventExporter(rig.Journal).ExportAsync(query, ExportFormat.Xlsx, stream, "en", Ct)).Value.ShouldBeGreaterThanOrEqualTo(1);

        stream.Position = 0;
        using var workbook = new ClosedXML.Excel.XLWorkbook(stream);
        workbook.Worksheet("Events").Cell(1, 1).GetString().ShouldBe("Time (UTC)");
        workbook.Worksheet("Events").Cell(2, 2).GetString().ShouldNotBeEmpty();
    }

    [Fact]
    public async Task EVT_I_006_Live_topic_resumes_after_a_reconnect_from_the_last_sequence()
    {
        var rig = await StartAsync(nameof(EVT_I_006_Live_topic_resumes_after_a_reconnect_from_the_last_sequence));
        var body = new EventRecordBody("doorPosition.forced", new Dictionary<string, WpValue> { ["n"] = WpValue.Int(1) }, Severity.Alarm);
        var first = await rig.Pipeline.Writer.AppendAsync([Device(rig, RecordKinds.Event, body)], Ct);
        var missed = Device(rig, RecordKinds.Event, body with { Payload = new Dictionary<string, WpValue> { ["n"] = WpValue.Int(2) } });
        await rig.Pipeline.Writer.AppendAsync([missed], Ct);

        using var subscription = rig.Topic.Subscribe(new EventFilter());
        var result = await EventsTopic.ResumeAsync(subscription, rig.Pipeline.Reader, rig.Projector, first[0], Ct);

        result.Value.Select(e => e.Id).ShouldBe([missed.Id]);
    }

    [Fact]
    public async Task EVT_I_007_Identity_sign_in_failures_appear_as_system_events()
    {
        var rig = await StartAsync(nameof(EVT_I_007_Identity_sign_in_failures_appear_as_system_events));
        var sink = new IdentitySystemEventSink(rig.Catalogue, rig.Publisher);

        await sink.PublishAsync(
            new IdentitySystemEvent(
                "identity.signInFailed", IdentitySystemEventSeverity.Warning,
                new Dictionary<string, string?> { ["login"] = "ana", ["clientKind"] = "web", ["until"] = null }, Now()),
            Ct);

        var items = await WaitForAsync(rig, Window(Now()), list => list.Any(e => e.Kind == "identity.signInFailed"));
        var e = items.Single(x => x.Kind == "identity.signInFailed");
        e.Category.ShouldBe(EventCategory.System);
        e.Severity.ShouldBe(Severity.Warning);
        e.Payload["clientKind"].AsString().ShouldBe("web");
        e.PersonalDataFields.ShouldContain("login");
    }

    [Fact]
    public async Task EVT_I_008_Operator_note_added_through_the_journal_is_visible_in_the_journal()
    {
        var rig = await StartAsync(nameof(EVT_I_008_Operator_note_added_through_the_journal_is_visible_in_the_journal));
        var author = UserId.From(Guid.CreateVersion7());

        var id = await rig.Journal.AddOperatorNoteAsync(new OperatorNoteRequest(author, "Lock re-keyed", rig.Door, null), Ct);

        var items = await WaitForAsync(rig, Window(Now()), list => list.Any(e => e.Category == EventCategory.Operator));
        var note = items.Single(e => e.Category == EventCategory.Operator);
        note.Id.ShouldBe(id.Value);
        note.Payload["text"].AsString().ShouldBe("Lock re-keyed");
        note.Origin.Id.ShouldBe(author.Value);
    }
}
