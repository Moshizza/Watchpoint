using System.Text.Json;
using System.Threading.Channels;
using MessagePack;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.State.Live;
using Watchpoint.State.Tests.Support;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.State.Tests;

public sealed class LiveTopicTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static MessagePackSerializerOptions Options => MessagePack.Resolvers.StandardResolver.Options;

    private static Fixture Create(int ring = 10_000) => new(ring);

    [Fact]
    public async Task API_U_037_Devices_topic_sends_a_snapshot_then_deltas_in_sequence_order()
    {
        using var f = Create();
        var door = f.AddDoor("Lobby door");
        f.Apply(door, "closed");
        var other = f.AddDoor("Other");

        var subscription = await f.SubscribeAsync($$$"""{"ids":["{{{door.Id.Value}}}"]}""");
        var outcome = await subscription.StartAsync(Ct);

        outcome.Resumed.ShouldBeFalse();
        var snapshot = f.Sink.Snapshots.Single().Items.Cast<DeviceStateItem>().Single();
        snapshot.Id.ShouldBe(door.Id.Value);
        snapshot.DisplayName.ShouldBe("Lobby door");
        snapshot.Kind.ShouldBe("device");
        snapshot.Properties["doorPosition.position"].ValueJson.ShouldNotBeNull().ShouldContain("closed");
        snapshot.Properties["doorPosition.position"].Quality.ShouldBe("good");
        f.Sink.Snapshots.Single().Sequence.ShouldBe(f.Fanout.LastSequence);

        f.Apply(door, "open");
        f.Apply(other, "open");
        f.Apply(door, "forced");

        await Eventually.UntilAsync(() => f.Sink.Deltas.Count == 2, because: "two deltas of the subscribed device", ct: Ct);
        var deltas = f.Sink.Deltas.Select(d => (DeviceStateDeltaItem)d.Item).ToList();
        deltas.Select(d => d.Seq).ShouldBe([.. deltas.Select(d => d.Seq).Order()]);
        deltas.ShouldAllBe(d => d.Id == door.Id.Value);
        deltas[0].Changed["doorPosition.position"].ValueJson.ShouldNotBeNull();
        deltas[1].Overall.ShouldBe("alarm");
        f.Sink.Deltas.ShouldAllBe(d => d.Key == door.Id.Value.ToString("N"));
        await subscription.DisposeAsync();
    }

    [Fact]
    public async Task API_U_038_Devices_topic_resolves_a_query_with_the_visible_scope()
    {
        using var f = Create();
        var server = ServerId.New();
        var mine = f.AddDoor("A", server);
        var hidden = f.AddDoor("B", server);
        f.AddDoor("C");

        var scoped = await f.SubscribeAsync($$$"""{"query":{"server":["{{{server.Value}}}"]}}""", scope: new Scope([mine.Id]));
        await scoped.StartAsync(Ct);
        var everything = Create();
        var e1 = everything.AddDoor("A", server);
        var e2 = everything.AddDoor("B", server);
        everything.AddDoor("C");
        var all = await everything.SubscribeAsync($$$"""{"query":{"server":["{{{server.Value}}}"]}}""");
        await all.StartAsync(Ct);

        f.Sink.Snapshots.Single().Items.Cast<DeviceStateItem>().Select(i => i.Id).ShouldBe([mine.Id.Value]);
        everything.Sink.Snapshots.Single().Items.Cast<DeviceStateItem>().Select(i => i.Id).Order().ShouldBe(new[] { e1.Id.Value, e2.Id.Value }.Order());
        hidden.ShouldNotBeNull();
        everything.Dispose();
    }

    [Fact]
    public async Task API_U_039_Devices_topic_refuses_too_many_devices_and_bad_filters()
    {
        using var f = Create();
        var server = ServerId.New();
        for (var i = 0; i < 5_001; i++)
        {
            f.Registry.CreateDevice(TestEntities.Door(serverId: server));
        }

        var tooMany = await f.Topic.CreateAsync(new User(null), Json($$$"""{"query":{"server":["{{{server.Value}}}"]}}"""), null, f.Sink, Ct);
        var tooManyIds = await f.Topic.CreateAsync(new User(null), Json("{\"ids\":[" + string.Join(",", Enumerable.Range(0, 2_001).Select(_ => "\"" + Guid.NewGuid() + "\"")) + "]}"), null, f.Sink, Ct);
        var neither = await f.Topic.CreateAsync(new User(null), Json("{}"), null, f.Sink, Ct);
        var badId = await f.Topic.CreateAsync(new User(null), Json("""{"ids":["x"]}"""), null, f.Sink, Ct);
        var badQuery = await f.Topic.CreateAsync(new User(null), Json("""{"query":{"server":["x"]}}"""), null, f.Sink, Ct);

        tooMany.Error.Code.Value.ShouldBe("api.live.too_many_devices");
        tooMany.Error.Args["max"].ShouldBe(5_000);
        tooManyIds.Error.Code.Value.ShouldBe("api.live.too_many_devices");
        tooManyIds.Error.Args["max"].ShouldBe(2_000);
        neither.Error.Code.Value.ShouldBe("api.live.filter_invalid");
        badId.Error.FieldErrors.ShouldContain(e => e.Path == "/ids/0");
        badQuery.Error.Code.Value.ShouldBe("api.live.filter_invalid");
        badQuery.Error.FieldErrors.ShouldContain(e => e.Path == "/query/server");
    }

    [Fact]
    public async Task API_U_040_UpdateSubscription_drops_removed_devices_and_snapshots_added_ones()
    {
        using var f = Create();
        var a = f.AddDoor("A");
        var b = f.AddDoor("B");
        f.Apply(a, "closed");
        f.Apply(b, "closed");
        var subscription = await f.SubscribeAsync($$$"""{"ids":["{{{a.Id.Value}}}"]}""");
        await subscription.StartAsync(Ct);

        var update = await subscription.UpdateFilterAsync(Json($$$"""{"ids":["{{{b.Id.Value}}}"]}"""), Ct);
        f.Apply(a, "open");
        f.Apply(b, "open");

        update.IsSuccess.ShouldBeTrue();
        f.Sink.Snapshots.Count.ShouldBe(2);
        f.Sink.Snapshots[1].Items.Cast<DeviceStateItem>().Select(i => i.Id).ShouldBe([b.Id.Value]);
        await Eventually.UntilAsync(() => f.Sink.Deltas.Count >= 1, because: "delta of the added device", ct: Ct);
        f.Sink.Deltas.ShouldAllBe(d => ((DeviceStateDeltaItem)d.Item).Id == b.Id.Value);
        (await subscription.UpdateFilterAsync(Json("{}"), Ct)).IsSuccess.ShouldBeFalse();
        await subscription.DisposeAsync();
    }

    [Fact]
    public async Task API_U_041_Resume_within_the_ring_delivers_the_missed_deltas_without_a_snapshot()
    {
        using var f = Create();
        var door = f.AddDoor("A");
        f.Apply(door, "closed");
        var seen = f.Fanout.LastSequence;
        f.Apply(door, "open");
        f.Apply(door, "closed");

        var subscription = await f.SubscribeAsync($$$"""{"ids":["{{{door.Id.Value}}}"]}""", resumeFrom: seen);
        var outcome = await subscription.StartAsync(Ct);

        outcome.Resumed.ShouldBeTrue();
        outcome.Sequence.ShouldBe(f.Fanout.LastSequence);
        f.Sink.Snapshots.ShouldBeEmpty();
        f.Sink.Deltas.Select(d => d.Sequence).ShouldBe([seen + 1, seen + 2]);
        await subscription.DisposeAsync();
    }

    [Fact]
    public async Task API_U_041_A_change_made_while_resuming_is_sent_once()
    {
        // It is in the ring and in the queue of the new listener: sent twice, the second one would look out of order.
        using var f = Create();
        var door = f.AddDoor("A");
        var seen = f.Fanout.LastSequence;
        using var feed = new HeldFeed(f.Fanout) { Subscribed = () => f.Apply(door, "open") };
        var topic = new DevicesTopic(f.Registry, f.Store, feed, new PersonalData(f.Types));
        var subscription = (await topic.CreateAsync(new User(null), Json($$$"""{"ids":["{{{door.Id.Value}}}"]}"""), seen, f.Sink, Ct)).Value;

        (await subscription.StartAsync(Ct)).Resumed.ShouldBeTrue();
        f.Apply(door, "closed");
        feed.Release();
        await Eventually.UntilAsync(() => f.Sink.Deltas.Any(d => d.Sequence == seen + 2), because: "the change after the resume", ct: Ct);

        f.Sink.Deltas.Select(d => d.Sequence).ShouldBe([seen + 1, seen + 2]);
        await subscription.DisposeAsync();
    }

    [Fact]
    public async Task API_U_042_Resume_outside_the_ring_falls_back_to_a_snapshot()
    {
        using var f = Create(ring: 10);
        var door = f.AddDoor("A");
        for (var i = 0; i < 50; i++)
        {
            f.Apply(door, i % 2 == 0 ? "open" : "closed");
        }

        var subscription = await f.SubscribeAsync($$$"""{"ids":["{{{door.Id.Value}}}"]}""", resumeFrom: 1);
        var outcome = await subscription.StartAsync(Ct);

        outcome.Resumed.ShouldBeFalse();
        f.Sink.Snapshots.Count.ShouldBe(1);
        await subscription.DisposeAsync();
    }

    [Fact]
    public async Task API_U_043_Delta_items_merge_paths_and_keep_the_latest_values()
    {
        var older = new DeviceStateDeltaItem(Guid.Empty, 5, new Dictionary<string, LivePropertyItem> { ["a"] = Prop("1"), ["b"] = Prop("2") }, null, "normal", false);
        var newer = new DeviceStateDeltaItem(Guid.Empty, 9, new Dictionary<string, LivePropertyItem> { ["b"] = Prop("3"), ["c"] = Prop("4") }, new LiveHealthItem("online", [], null, null, null), null, null);

        var merged = (DeviceStateDeltaItem)older.Merge(newer);

        merged.Seq.ShouldBe(9);
        merged.Changed.Keys.Order().ShouldBe(["a", "b", "c"]);
        merged.Changed["b"].ValueJson.ShouldBe("3");
        merged.Health.ShouldNotBeNull();
        merged.Overall.ShouldBe("normal");
        await Task.CompletedTask;
    }

    [Fact]
    public async Task API_U_045_State_feed_overflow_resyncs_the_subscription()
    {
        using var f = Create();
        var door = f.AddDoor("A");
        f.Apply(door, "closed");
        var subscription = await f.SubscribeAsync($$$"""{"ids":["{{{door.Id.Value}}}"]}""");
        await subscription.StartAsync(Ct);

        await subscription.ResyncAsync("rightsChanged", Ct);

        f.Sink.Resyncs.ShouldBe(["rightsChanged"]);
        f.Sink.Snapshots.Count.ShouldBe(2);
        await subscription.DisposeAsync();
    }

    [Fact]
    public async Task STA_U_105_Personal_data_is_hidden_per_device_and_a_right_taken_away_holds_for_the_next_message()
    {
        using var f = Create();
        f.Types.Add(TestTypes.DoorWithAccess());
        var a = f.AddDoor("A");
        var b = f.AddDoor("B");
        f.Access(a, "Ann Example");
        f.Access(b, "Ben Example");
        var personal = new Scope([a.Id]);
        var subscription = await f.SubscribeAsync($$$"""{"ids":["{{{a.Id.Value}}}","{{{b.Id.Value}}}"]}""", scope: new Scope([a.Id, b.Id]), personal: personal);
        await subscription.StartAsync(Ct);
        string Snapshot(Watchpoint.Registry.Contracts.Device device) =>
            Holder(f.Sink.Snapshots[^1].Items.Cast<DeviceStateItem>().Single(i => i.Id == device.Id.Value).Properties[TestTypes.LastAccess.Value]);

        Snapshot(a).ShouldBe("granted Ann Example");
        Snapshot(b).ShouldBe("granted •••");

        f.Access(a, "Ada Example");
        f.Access(b, "Bob Example");
        await Eventually.UntilAsync(() => f.Sink.Deltas.Count == 2, ct: Ct);
        Delta(a).ShouldBe("granted Ada Example");
        Delta(b).ShouldBe("granted •••");

        personal.Devices = new HashSet<DeviceId>();
        await subscription.ResyncAsync("rightsChanged", Ct);
        Snapshot(a).ShouldBe("granted •••");
        f.Access(a, "Amy Example");
        await Eventually.UntilAsync(() => f.Sink.Deltas.Count == 3, ct: Ct);
        Delta(a).ShouldBe("granted •••");
        await subscription.DisposeAsync();

        string Delta(Watchpoint.Registry.Contracts.Device device) =>
            Holder(f.Sink.Deltas.Select(d => d.Item).Cast<DeviceStateDeltaItem>().Last(i => i.Id == device.Id.Value).Changed[TestTypes.LastAccess.Value]);

        static string Holder(LivePropertyItem property)
        {
            using var json = JsonDocument.Parse(property.ValueJson!);
            var access = json.RootElement.GetProperty("v");
            return $"{access.GetProperty("result").GetString()} {access.GetProperty("holderName").GetString()}";
        }
    }

    [Fact]
    public async Task STA_U_114_A_clearing_reaches_an_open_list_without_moving_the_times_of_the_property()
    {
        using var f = Create();
        f.Types.Add(TestTypes.DoorWithAccess());
        var door = f.AddDoor("A");
        f.Access(door, "Ann Example", "h-1");
        var subscription = await f.SubscribeAsync($$$"""{"ids":["{{{door.Id.Value}}}"]}""");
        await subscription.StartAsync(Ct);
        var before = f.Sink.Snapshots[^1].Items.Cast<DeviceStateItem>().Single().Properties[TestTypes.LastAccess.Value];
        before.ValueJson!.ShouldContain("Ann Example");
        var changed = f.Sink.Snapshots[^1].Items.Cast<DeviceStateItem>().Single().UpdatedAt;

        f.Erase(door, "h-1", after: TimeSpan.FromMinutes(5));

        await Eventually.UntilAsync(() => f.Sink.Deltas.Count == 1, ct: Ct);
        var after = f.Sink.Deltas[0].Item.ShouldBeOfType<DeviceStateDeltaItem>().Changed[TestTypes.LastAccess.Value];
        after.ValueJson!.ShouldContain("granted");
        after.ValueJson!.ShouldNotContain("holder");
        after.Sequence.ShouldBeGreaterThan(before.Sequence, "it names the record the value is from");
        (after with { ValueJson = before.ValueJson, Sequence = before.Sequence }).ShouldBe(before, "the times and the quality stay");

        // The device list shows this one as "last changed".
        f.Sink.Deltas[0].Item.ShouldBeOfType<DeviceStateDeltaItem>().UpdatedAt.ShouldBe(changed);
        await subscription.ResyncAsync("rightsChanged", Ct);
        f.Sink.Snapshots[^1].Items.Cast<DeviceStateItem>().Single().UpdatedAt.ShouldBe(changed);
        await subscription.DisposeAsync();
    }

    [Fact]
    public async Task STA_U_118_A_change_brings_the_time_of_the_last_change_to_an_open_list()
    {
        using var f = Create();
        var door = f.AddDoor("A");
        var subscription = await f.SubscribeAsync($$$"""{"ids":["{{{door.Id.Value}}}"]}""");
        await subscription.StartAsync(Ct);
        var opened = f.Sink.Snapshots[^1].Items.Cast<DeviceStateItem>().Single().UpdatedAt;

        f.Advance(TimeSpan.FromMinutes(5));
        f.Apply(door, "open");

        await Eventually.UntilAsync(() => f.Sink.Deltas.Count == 1, ct: Ct);
        var delta = f.Sink.Deltas[0].Item.ShouldBeOfType<DeviceStateDeltaItem>();
        delta.UpdatedAt.ShouldBe(opened.AddMinutes(5));
        (delta with { UpdatedAt = opened }).Merge(delta).ShouldBeOfType<DeviceStateDeltaItem>().UpdatedAt.ShouldBe(delta.UpdatedAt, "the later one");
        await subscription.DisposeAsync();
    }

    [Fact]
    public async Task API_U_048_Resync_re_resolves_the_filter_with_the_current_scope()
    {
        using var f = Create();
        var server = ServerId.New();
        var a = f.AddDoor("A", server);
        var b = f.AddDoor("B", server);
        var scope = new Scope([a.Id, b.Id]);
        var subscription = await f.SubscribeAsync($$$"""{"query":{"server":["{{{server.Value}}}"]}}""", scope: scope);
        await subscription.StartAsync(Ct);
        f.Sink.Snapshots.Single().Items.Count.ShouldBe(2);

        scope.Devices = new HashSet<DeviceId> { a.Id };
        await subscription.ResyncAsync("rightsChanged", Ct);

        f.Sink.Resyncs.ShouldBe(["rightsChanged"]);
        f.Sink.Snapshots[1].Items.Cast<DeviceStateItem>().Select(i => i.Id).ShouldBe([a.Id.Value]);
        await subscription.DisposeAsync();
    }

    [Fact]
    public async Task API_U_101_Devices_of_the_old_rights_are_not_delivered_while_the_new_ones_cannot_be_read()
    {
        using var f = Create();
        var a = f.AddDoor("A");
        var scope = new Scope([a.Id]);
        var subscription = await f.SubscribeAsync($$$"""{"ids":["{{{a.Id.Value}}}"]}""", scope: scope);
        await subscription.StartAsync(Ct);

        scope.Unreadable = true;
        await Should.ThrowAsync<TimeoutException>(async () => await subscription.ResyncAsync("rightsChanged", Ct));
        f.Apply(a, "open");
        f.Apply(a, "forced");

        f.Sink.Resyncs.ShouldBe(["rightsChanged"]);
        f.Sink.Snapshots.Count.ShouldBe(1);
        f.Sink.Deltas.ShouldBeEmpty();

        // Read again by itself once the rights can be.
        scope.Unreadable = false;
        await Eventually.UntilAsync(() => f.Sink.Snapshots.Count == 2, because: "the snapshot under the new rights", ct: Ct);
        f.Sink.Snapshots[1].Items.Cast<DeviceStateItem>().Select(i => i.Id).ShouldBe([a.Id.Value]);
        await subscription.DisposeAsync();
    }

    [Fact]
    public async Task API_U_102_A_query_that_no_longer_resolves_after_a_change_of_rights_keeps_only_what_is_still_visible()
    {
        using var f = Create();
        var server = ServerId.New();
        var a = f.AddDoor("A", server);
        var b = f.AddDoor("B", server);
        var scope = new Scope([a.Id, b.Id]);
        var subscription = await f.SubscribeAsync($$$"""{"query":{"server":["{{{server.Value}}}"]}}""", scope: scope);
        await subscription.StartAsync(Ct);

        // b goes; so many others come that the query is refused.
        HashSet<DeviceId> visible = [a.Id];
        for (var i = 0; i < 5_001; i++)
        {
            var more = TestEntities.Door(serverId: server);
            f.Registry.CreateDevice(more);
            visible.Add(more.Id);
        }

        scope.Devices = visible;
        await subscription.ResyncAsync("rightsChanged", Ct);
        f.Apply(b, "open");
        f.Apply(a, "open");

        f.Sink.Resyncs.ShouldBe(["rightsChanged", "filterInvalidated"]);
        f.Sink.Snapshots[1].Items.Cast<DeviceStateItem>().Select(i => i.Id).ShouldBe([a.Id.Value]);
        await Eventually.UntilAsync(() => f.Sink.Deltas.Count >= 1, because: "the delta of the door still seen", ct: Ct);
        f.Sink.Deltas.ShouldAllBe(d => ((DeviceStateDeltaItem)d.Item).Id == a.Id.Value);
        await subscription.DisposeAsync();
    }

    [Fact]
    public async Task API_U_103_Counts_are_dropped_on_a_change_of_rights_before_the_rights_are_read()
    {
        using var f = Create();
        var floor = TestEntities.Location(path: "/a/");
        f.Registry.SeedLocation(floor);
        var door = f.AddDoor("A", location: floor.Id);
        var scope = new Scope([door.Id]);
        var topic = new AggregatesTopic(new VisibleAggregates(f.Store, f.Fanout), f.Store, f.Fanout);
        var subscription = (await topic.CreateAsync(new User(scope), Json($$$"""{"scopes":[{"kind":"location","id":"{{{floor.Id.Value}}}"}]}"""), null, f.Sink, Ct)).Value;
        await subscription.StartAsync(Ct);

        scope.Unreadable = true;
        await subscription.ResyncAsync("rightsChanged", Ct);

        f.Sink.Resyncs.ShouldBe(["rightsChanged"]);
        f.Sink.Snapshots.Count.ShouldBe(1);
        f.Sink.Deltas.ShouldBeEmpty();
        await subscription.DisposeAsync();
    }

    [Fact]
    public async Task API_U_051_Aggregates_topic_sends_a_snapshot_and_deltas_only_for_changed_scopes()
    {
        using var f = Create();
        var floorA = TestEntities.Location(path: "/a/");
        var floorB = TestEntities.Location(path: "/b/");
        f.Registry.SeedLocation(floorA);
        f.Registry.SeedLocation(floorB);
        var inA = f.AddDoor("A", location: floorA.Id);
        f.AddDoor("B", location: floorB.Id);
        f.Apply(inA, "closed");
        var topic = new AggregatesTopic(new VisibleAggregates(f.Store, f.Fanout), f.Store, f.Fanout);
        var created = await topic.CreateAsync(new User(null), Json($$$"""{"scopes":[{"kind":"location","id":"{{{floorA.Id.Value}}}"},{"kind":"location","id":"{{{floorB.Id.Value}}}"}]}"""), null, f.Sink, Ct);
        var subscription = created.Value;

        await subscription.StartAsync(Ct);
        var snapshot = f.Sink.Snapshots.Single().Items.Cast<AggregateItem>().ToList();
        f.Apply(inA, "forced");

        snapshot.Select(s => (s.Kind, s.Total)).ShouldBe([("location", 1), ("location", 1)]);
        snapshot.Single(s => s.ScopeId == floorA.Id.Value).ByState["normal"].ShouldBe(1);
        await Eventually.UntilAsync(() => f.Sink.Deltas.Count == 1, because: "one changed scope", ct: Ct);
        var delta = (AggregateItem)((AggregateDelta)f.Sink.Deltas.Single().Item).Items.ShouldHaveSingleItem();
        delta.ScopeId.ShouldBe(floorA.Id.Value);
        delta.ByState["alarm"].ShouldBe(1);
        delta.ByState.ContainsKey("normal").ShouldBeFalse();
        (await topic.CreateAsync(new User(null), Json("""{"scopes":[{"kind":"nope","id":"x"}]}"""), null, f.Sink, Ct)).IsSuccess.ShouldBeFalse();
        await subscription.DisposeAsync();
    }

    [Fact]
    public async Task API_U_061_Devices_topic_reports_server_availability_when_the_overall_state_does_not_change()
    {
        // A device in maintenance keeps its overall state when its server is lost: its values must still turn stale on
        // an open page, and be current again afterwards (STA §4).
        using var f = Create();
        var server = f.AddServer();
        var door = f.AddDoor("A", server, maintenance: true);
        f.Health(server, Connectivity.Online);
        var subscription = await f.SubscribeAsync($$$"""{"ids":["{{{door.Id.Value}}}"]}""");
        await subscription.StartAsync(Ct);

        f.Health(server, Connectivity.Unknown);
        await Eventually.UntilAsync(() => f.Sink.Deltas.Count == 1, because: "the device became unavailable", ct: Ct);
        f.Health(server, Connectivity.Online);
        await Eventually.UntilAsync(() => f.Sink.Deltas.Count == 2, because: "the device is available again", ct: Ct);

        var deltas = f.Sink.Deltas.Select(d => (DeviceStateDeltaItem)d.Item).ToList();
        deltas.ShouldAllBe(d => d.Overall == null);
        deltas.Select(d => d.ServerUnavailable).ShouldBe([true, false]);
        deltas[1].Changed["doorPosition.position"].Quality.ShouldBe("good");
        await subscription.DisposeAsync();
    }

    [Fact]
    public async Task API_U_062_A_snapshot_of_added_items_does_not_outrank_deltas_still_on_their_way()
    {
        // The client takes the sequence of a snapshot as its position, also when it holds the added items only (API
        // §8.4): a change of another item that is numbered but not sent yet must keep a greater sequence.
        using var f = Create();
        var a = f.AddDoor("A");
        var b = f.AddDoor("B");
        using var feed = new HeldFeed(f.Fanout);
        var topic = new DevicesTopic(f.Registry, f.Store, feed, new PersonalData(f.Types));
        var subscription = (await topic.CreateAsync(new User(null), Json($$$"""{"ids":["{{{a.Id.Value}}}"]}"""), null, f.Sink, Ct)).Value;
        await subscription.StartAsync(Ct);

        f.Apply(a, "open");
        await subscription.UpdateFilterAsync(Json($$$"""{"ids":["{{{a.Id.Value}}}","{{{b.Id.Value}}}"]}"""), Ct);
        feed.Release();
        await Eventually.UntilAsync(() => f.Sink.Deltas.Count == 1, because: "the change of the first device", ct: Ct);

        f.Sink.Snapshots.Count.ShouldBe(2);
        f.Sink.Snapshots[1].Items.Cast<DeviceStateItem>().Select(i => i.Id).ShouldBe([b.Id.Value]);
        f.Sink.Deltas.Single().Sequence.ShouldBeGreaterThan(f.Sink.Snapshots[1].Sequence);
        await subscription.DisposeAsync();

        // The same after a resume that missed nothing: its position is where it resumed.
        var resumedAt = f.Fanout.LastSequence;
        var resumed = (await topic.CreateAsync(new User(null), Json($$$"""{"ids":["{{{a.Id.Value}}}"]}"""), resumedAt, f.Sink, Ct)).Value;
        (await resumed.StartAsync(Ct)).Resumed.ShouldBeTrue();
        await resumed.UpdateFilterAsync(Json($$$"""{"ids":["{{{b.Id.Value}}}"]}"""), Ct);
        f.Sink.Snapshots[2].Sequence.ShouldBe(resumedAt);
        await resumed.DisposeAsync();
    }

    [Fact]
    public async Task API_U_062_An_aggregates_snapshot_of_added_scopes_does_not_outrank_deltas_still_on_their_way()
    {
        using var f = Create();
        var floorA = TestEntities.Location(path: "/a/");
        var floorB = TestEntities.Location(path: "/b/");
        f.Registry.SeedLocation(floorA);
        f.Registry.SeedLocation(floorB);
        var inA = f.AddDoor("A", location: floorA.Id);
        using var feed = new HeldFeed(f.Fanout);
        var topic = new AggregatesTopic(new VisibleAggregates(f.Store, f.Fanout), f.Store, feed);
        var subscription = (await topic.CreateAsync(new User(null), Json($$$"""{"scopes":[{"kind":"location","id":"{{{floorA.Id.Value}}}"}]}"""), null, f.Sink, Ct)).Value;
        await subscription.StartAsync(Ct);

        f.Apply(inA, "forced");
        await subscription.UpdateFilterAsync(Json($$$"""{"scopes":[{"kind":"location","id":"{{{floorA.Id.Value}}}"},{"kind":"location","id":"{{{floorB.Id.Value}}}"}]}"""), Ct);
        feed.Release();
        await Eventually.UntilAsync(() => f.Sink.Deltas.Count == 1, because: "the count of the first location", ct: Ct);

        f.Sink.Deltas.Single().Sequence.ShouldBeGreaterThan(f.Sink.Snapshots[1].Sequence);
        await subscription.DisposeAsync();
    }

    [Fact]
    public async Task API_U_062_A_change_the_aggregates_snapshot_already_holds_does_not_use_up_newer_counts()
    {
        // The client ignores a delta at the sequence of the snapshot: counts sent with it would be lost, and not sent
        // again with the change that produced them.
        using var f = Create();
        var floor = TestEntities.Location(path: "/a/");
        f.Registry.SeedLocation(floor);
        var door = f.AddDoor("A", location: floor.Id);
        using var feed = new HeldFeed(f.Fanout);
        var topic = new AggregatesTopic(new VisibleAggregates(f.Store, f.Fanout), f.Store, feed);
        var subscription = (await topic.CreateAsync(new User(null), Json($$$"""{"scopes":[{"kind":"location","id":"{{{floor.Id.Value}}}"}]}"""), null, f.Sink, Ct)).Value;
        await subscription.StartAsync(Ct);

        f.Apply(door, "forced");
        await subscription.ResyncAsync("overflow", Ct);
        f.Apply(door, "closed");
        feed.Release();
        await Eventually.UntilAsync(() => f.Sink.Deltas.Count == 1, because: "the counts after the snapshot", ct: Ct);

        f.Sink.Deltas.Single().Sequence.ShouldBeGreaterThan(f.Sink.Snapshots[1].Sequence);
        await subscription.DisposeAsync();
    }

    [Fact]
    public async Task API_U_063_Aggregates_topic_sends_every_scope_of_one_change_in_one_delta()
    {
        // A location and its parents change together, under one sequence: separate deltas would share it, and the
        // client keeps only the first delta of a sequence (API §8.4).
        using var f = Create();
        var building = TestEntities.Location(path: "/b/");
        var floor = TestEntities.Location(path: "/b/f/", parentId: building.Id);
        f.Registry.SeedLocation(building);
        f.Registry.SeedLocation(floor);
        var door = f.AddDoor("A", location: floor.Id);
        var topic = new AggregatesTopic(new VisibleAggregates(f.Store, f.Fanout), f.Store, f.Fanout);
        var subscription = (await topic.CreateAsync(new User(null), Json($$$"""{"scopes":[{"kind":"location","id":"{{{building.Id.Value}}}"},{"kind":"location","id":"{{{floor.Id.Value}}}"}]}"""), null, f.Sink, Ct)).Value;
        await subscription.StartAsync(Ct);

        f.Apply(door, "forced");
        await Eventually.UntilAsync(() => f.Sink.Deltas.Count > 0, because: "the changed counts", ct: Ct);
        f.Apply(door, "closed");
        await Eventually.UntilAsync(() => f.Sink.Deltas.Count > 1, because: "the changed counts", ct: Ct);

        f.Sink.Deltas.Select(d => d.Sequence).ShouldBeUnique();
        f.Sink.Deltas.Count.ShouldBe(2);
        var first = f.Sink.Deltas[0].Item.ShouldBeAssignableTo<ILiveDeltaBatch>().ShouldNotBeNull();
        first.Items.Cast<AggregateItem>().Select(i => i.ScopeId).Order().ShouldBe(new[] { building.Id.Value, floor.Id.Value }.Order());
        first.Items.Cast<AggregateItem>().ShouldAllBe(i => i.ByState["alarm"] == 1);

        // Pending deltas still merge: the latest counts of every scope.
        var merged = ((ILiveDeltaBatch)((ILiveDeltaItem)first).Merge(f.Sink.Deltas[1].Item)).Items.Cast<AggregateItem>().ToList();
        merged.Count.ShouldBe(2);
        merged.ShouldAllBe(i => i.ByState["normal"] == 1);
        await subscription.DisposeAsync();
    }

    [Fact]
    public void API_U_055_MessagePack_round_trip_of_the_state_item_types()
    {
        var health = new LiveHealthItem("online", ["f1"], "why", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        var state = new DeviceStateItem(Guid.NewGuid(), "Lobby", "device", "ac.door", "1.0.0", "alarm", "alarm", "doorPosition.position", false, health,
            new Dictionary<string, LivePropertyItem> { ["p"] = Prop("true") }, 12, DateTimeOffset.UnixEpoch);
        var delta = new DeviceStateDeltaItem(Guid.NewGuid(), 13, new Dictionary<string, LivePropertyItem> { ["p"] = Prop("null") }, health, "normal", true, DateTimeOffset.UnixEpoch);
        var aggregate = new AggregateItem("location", Guid.NewGuid(), 3, new Dictionary<string, int> { ["alarm"] = 1 });

        RoundTrip(state).ShouldBe(state, new ItemComparer());
        RoundTrip(delta).ShouldBe(delta, new ItemComparer());
        RoundTrip(aggregate).ShouldBe(aggregate, new ItemComparer());
        // Schema snapshot: the positional keys are the wire contract.
        MessagePackSerializer.ConvertToJson(MessagePackSerializer.Serialize(aggregate with { ScopeId = Guid.Empty }, Options, Ct), Options, Ct)
            .ShouldBe("""["location","00000000-0000-0000-0000-000000000000",3,{"alarm":1}]""");
        MessagePackSerializer.ConvertToJson(MessagePackSerializer.Serialize(delta with { Id = Guid.Empty, Health = null }, Options, Ct), Options, Ct)
            .ShouldBe("""["00000000-0000-0000-0000-000000000000",13,{"p":["null","good",null,null,null,1]},null,"normal",true,["1970-01-01T00:00:00.0000000Z",0]]""");
    }

    private static LivePropertyItem Prop(string json) => new(json, "good", null, null, null, 1);

    private static T RoundTrip<T>(T value) => MessagePackSerializer.Deserialize<T>(MessagePackSerializer.Serialize(value, Options), Options);

    private sealed class ItemComparer : IEqualityComparer<object>
    {
        public new bool Equals(object? x, object? y) =>
            MessagePackSerializer.Serialize(x!, Options).AsSpan().SequenceEqual(MessagePackSerializer.Serialize(y!, Options));

        public int GetHashCode(object obj) => 0;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly StateFixture _state;

        public Fixture(int ring)
        {
            _state = new StateFixture(ring);
            _state.Types.Add(TestTypes.Door());
            Topic = new DevicesTopic(_state.Registry, _state.Store, _state.Fanout, new PersonalData(_state.Types));
            Sink = new RecordingSink();
        }

        public Watchpoint.State.Tests.Fakes.FakeRegistryReader Registry => _state.Registry;

        public Watchpoint.State.Tests.Fakes.FakeTypeCatalog Types => _state.Types;

        public Watchpoint.State.Internal.StateStore Store => _state.Store;

        public Watchpoint.State.Internal.ChangeFanout Fanout => _state.Fanout;

        public DevicesTopic Topic { get; }

        public RecordingSink Sink { get; }

        public ServerId AddServer()
        {
            _state.Types.Add(TestTypes.Server());
            var server = TestEntities.Server();
            _state.Registry.CreateServer(server);
            return server.Id;
        }

        public void Health(ServerId server, Connectivity connectivity) => _state.Apply(_state.Records.Health(null, server, connectivity));

        public Watchpoint.Registry.Contracts.Device AddDoor(string name, ServerId? server = null, LocationId? location = null, bool maintenance = false)
        {
            var device = TestEntities.Door(serverId: server, locationId: location) with { VendorName = name, Maintenance = maintenance };
            _state.Registry.CreateDevice(device);
            _state.Apply(_state.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum("closed")));
            return device;
        }

        public void Apply(Watchpoint.Registry.Contracts.Device device, string position) =>
            _state.Apply(_state.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum(position)));

        public void Advance(TimeSpan by) => _state.Time.Advance(by);

        public void Access(Watchpoint.Registry.Contracts.Device device, string holder) =>
            _state.Apply(_state.Records.Property(device.Id, null, TestTypes.LastAccess, TestTypes.Access(holder)));

        public void Access(Watchpoint.Registry.Contracts.Device device, string holder, string reference) =>
            _state.Apply(_state.Records.Property(device.Id, null, TestTypes.LastAccess, TestTypes.Access(holder, reference)));

        public void Erase(Watchpoint.Registry.Contracts.Device device, string reference, TimeSpan after)
        {
            _state.Time.Advance(after);
            _state.Append(_state.Personal.OfPerson(Watchpoint.Pipeline.Contracts.Partitioning.Of(device.Id), _state.Time.GetUtcNow(), reference)).ShouldHaveSingleItem();
        }

        public async Task<ILiveSubscription> SubscribeAsync(string filter, long? resumeFrom = null, Scope? scope = null, Scope? personal = null)
        {
            var created = await Topic.CreateAsync(new User(scope, personal), Json(filter), resumeFrom, Sink, Ct);
            return created.Value;
        }

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// A change feed that numbers changes at once but holds their delivery until <see cref="Release"/>, then hands them
    /// over one per batch: the next one follows when the topic has drained the previous one (it then reads
    /// <see cref="IStateChangeListener.Overflowed"/>).
    /// </summary>
    private sealed class HeldFeed(IStateChangeFeed inner) : IStateChangeFeed, IDisposable
    {
        private Listener? _listener;

        public long LastSequence => inner.LastSequence;

        /// <summary>Runs right after a listener registered, before the topic reads its snapshot or resumes.</summary>
        public Action? Subscribed { get; init; }

        public void Release() => _listener!.Next();

        public void Dispose() => _listener?.Dispose();

        public IReadOnlyList<StateChange>? GetChangesSince(long sequence, int max) => inner.GetChangesSince(sequence, max);

        public IStateChangeListener Subscribe(string name, int capacity)
        {
            _listener = new Listener(inner.Subscribe(name, capacity));
            Subscribed?.Invoke();
            return _listener;
        }

        private sealed class Listener(IStateChangeListener inner) : IStateChangeListener
        {
            private readonly Channel<StateChange> _out = Channel.CreateUnbounded<StateChange>();

            public ChannelReader<StateChange> Changes => _out.Reader;

            public bool Overflowed
            {
                get
                {
                    Next();
                    return inner.Overflowed;
                }
            }

            public void Next()
            {
                if (inner.Changes.TryRead(out var change))
                {
                    _out.Writer.TryWrite(change);
                }
            }

            public void Dispose() => inner.Dispose();
        }
    }

    private sealed class Scope(IEnumerable<DeviceId> devices) : IVisibleScope
    {
        public IReadOnlySet<DeviceId>? Devices { get; set; } = devices.ToHashSet();

        /// <summary>The rights cannot be read.</summary>
        public bool Unreadable { get; set; }

        public bool IsEverything => false;
    }

    private sealed class User(IVisibleScope? scope, IVisibleScope? personal = null) : ICurrentUser
    {
        public bool IsAuthenticated => true;

        public UserId UserId => default;

        public SessionId SessionId => default;

        public ClientKind ClientKind => ClientKind.Desktop;

        public bool IsAdministrator => true;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(true);

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) =>
            scope is Scope { Unreadable: true } ? throw new TimeoutException("rights") : ValueTask.FromResult((permission.Value == PersonalData.Permission ? personal ?? scope : scope) ?? EverythingScope.Instance);
    }

    internal sealed class RecordingSink : ILiveSink
    {
        private readonly List<(long Sequence, List<object> Items)> _snapshots = [];
        private readonly List<(long Sequence, object Item, string? Key)> _deltas = [];
        private readonly List<string> _resyncs = [];
        private readonly List<object> _chunk = [];

        public string SubscriptionId => "s";

        public List<(long Sequence, List<object> Items)> Snapshots
        {
            get
            {
                lock (_snapshots)
                {
                    return [.. _snapshots];
                }
            }
        }

        public List<(long Sequence, object Item, string? Key)> Deltas
        {
            get
            {
                lock (_deltas)
                {
                    return [.. _deltas];
                }
            }
        }

        public List<string> Resyncs
        {
            get
            {
                lock (_resyncs)
                {
                    return [.. _resyncs];
                }
            }
        }

        public void Snapshot(long sequence, IReadOnlyList<object> items, bool last)
        {
            lock (_snapshots)
            {
                _chunk.AddRange(items);
                if (last)
                {
                    _snapshots.Add((sequence, [.. _chunk]));
                    _chunk.Clear();
                }
            }
        }

        public void Delta(long sequence, object item, string? coalesceKey)
        {
            lock (_deltas)
            {
                _deltas.Add((sequence, item, coalesceKey));
            }
        }

        public void Resync(string reason)
        {
            lock (_resyncs)
            {
                _resyncs.Add(reason);
            }
        }
    }
}
