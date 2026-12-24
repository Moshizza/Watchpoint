using System.Text.Json;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.State.Live;
using Watchpoint.State.Tests.Support;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.State.Tests;

/// <summary>The counts by state within what a user may see (spec STA §6.4).</summary>
public sealed class VisibleAggregatesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void STA_U_075_Aggregates_count_devices_not_servers()
    {
        var w = new World();

        w.Count(EverythingScope.Instance, w.Site).Total.ShouldBe(3);
        w.Count(EverythingScope.Instance, w.ServerScope).Total.ShouldBe(3);
        w.Count(EverythingScope.Instance, w.Building).Total.ShouldBe(3);
    }

    [Fact]
    public void STA_U_076_A_partly_visible_scope_counts_only_the_visible_devices()
    {
        var w = new World();
        var mine = new Scope(w.Mine.Id);

        foreach (var scope in new[] { w.Site, w.ServerScope, w.TagScope, w.Building })
        {
            var counts = w.Count(mine, scope);
            counts.Total.ShouldBe(1, scope.Kind.ToString());
            counts.ByState.Values.Sum().ShouldBe(1, scope.Kind.ToString());
        }

        w.Count(mine, w.FloorA).Total.ShouldBe(1);

        // All of floor B is visible: the same counts as for everyone.
        w.Count(new Scope(w.HiddenB.Id), w.FloorB).Total.ShouldBe(w.Count(EverythingScope.Instance, w.FloorB).Total);
        w.Aggregates.OpenSets.ShouldBe(0);
    }

    [Fact]
    public void STA_U_077_A_scope_without_a_visible_device_counts_like_one_that_does_not_exist()
    {
        var w = new World();

        foreach (var scope in new[] { w.FloorB, new AggregateScope(AggregateScopeKind.Location, Guid.NewGuid()) })
        {
            var counts = w.Count(new Scope(w.Mine.Id), scope);
            counts.Total.ShouldBe(0);
            counts.ByState.ShouldBeEmpty();
        }

        w.Count(new Scope(), w.Site).Total.ShouldBe(0);
    }

    [Fact]
    public async Task API_U_083_Aggregates_topic_counts_and_follows_only_the_visible_devices()
    {
        var w = new World();
        var user = new User(new Scope(w.Mine.Id));
        var sink = new LiveTopicTests.RecordingSink();
        var subscription = await w.SubscribeAsync(user, sink, w.Site, w.FloorA, w.FloorB);

        var snapshot = sink.Snapshots.Single().Items.Cast<AggregateItem>().ToDictionary(i => i.ScopeId);
        snapshot[w.Site.Id].Total.ShouldBe(1);
        snapshot[w.FloorA.Id].Total.ShouldBe(1);
        snapshot[w.FloorB.Id].Total.ShouldBe(0);

        w.Apply(w.HiddenA, "forced");
        w.Apply(w.Mine, "forced");

        await Eventually.UntilAsync(() => Items(sink).Any(i => i.ScopeId == w.Site.Id && i.ByState.GetValueOrDefault("alarm") == 1), because: "the visible alarm", ct: Ct);
        Items(sink).ShouldAllBe(i => i.ScopeId != w.FloorB.Id && i.Total == 1 && i.ByState.Values.Sum() == 1);
        await subscription.DisposeAsync();
        w.Aggregates.OpenSets.ShouldBe(0);
    }

    [Fact]
    public async Task API_U_084_Aggregates_follow_a_change_of_rights_at_once()
    {
        var w = new World();
        var user = new User(new Scope(w.Mine.Id, w.HiddenA.Id, w.HiddenB.Id));
        var sink = new LiveTopicTests.RecordingSink();
        var other = new LiveTopicTests.RecordingSink();
        var subscription = await w.SubscribeAsync(user, sink, w.Site);
        var second = await w.SubscribeAsync(new User(new Scope(w.Mine.Id, w.HiddenA.Id, w.HiddenB.Id)), other, w.Site);
        sink.Snapshots.Single().Items.Cast<AggregateItem>().Single().Total.ShouldBe(3);

        user.Visible = new Scope(w.Mine.Id);
        await subscription.ResyncAsync("rightsChanged", Ct);
        sink.Snapshots[^1].Items.Cast<AggregateItem>().Single().Total.ShouldBe(1);

        user.Visible = new Scope();
        await subscription.ResyncAsync("rightsChanged", Ct);
        sink.Snapshots[^1].Items.Cast<AggregateItem>().Single().Total.ShouldBe(0);

        user.Visible = EverythingScope.Instance;
        await subscription.ResyncAsync("rightsChanged", Ct);
        sink.Snapshots[^1].Items.Cast<AggregateItem>().Single().Total.ShouldBe(3);

        w.Aggregates.OpenSets.ShouldBe(1);
        await subscription.DisposeAsync();
        await second.DisposeAsync();
        w.Aggregates.OpenSets.ShouldBe(0);
    }

    [Fact]
    public async Task API_U_085_Aggregates_follow_a_device_that_moves_without_changing_state()
    {
        var w = new World();
        var sink = new LiveTopicTests.RecordingSink();
        var subscription = await w.SubscribeAsync(new User(new Scope(w.Mine.Id, w.HiddenA.Id)), sink, w.FloorB);

        w.State.Registry.UpdateDevice(w.HiddenA with { LocationId = LocationId.From(w.FloorB.Id), Version = 2 });

        await Eventually.UntilAsync(() => Items(sink).Any(i => i.Total == 1), because: "the moved visible device", ct: Ct);
        await subscription.DisposeAsync();
    }

    [Fact]
    public async Task API_U_086_Aggregates_count_again_after_the_rights_could_not_be_read()
    {
        var w = new World();
        var user = new User(new Scope(w.Mine.Id, w.HiddenA.Id));
        var sink = new LiveTopicTests.RecordingSink();
        var subscription = await w.SubscribeAsync(user, sink, w.Site);

        // The rights are lost in part, and reading them fails: nothing is sent, on a change or on the resync.
        user.Visible = new Scope(w.Mine.Id);
        user.Failing = true;
        w.Apply(w.HiddenA, "forced");
        await Eventually.UntilAsync(() => user.Failures > 0, because: "the failed count of the change", ct: Ct);
        await subscription.ResyncAsync("rightsChanged", Ct);

        sink.Deltas.ShouldBeEmpty();
        sink.Snapshots.Count.ShouldBe(1);

        // No further change: the list is counted again by itself.
        user.Failing = false;
        await Eventually.UntilAsync(() => sink.Snapshots.Count == 2, because: "the count made again", ct: Ct);
        sink.Snapshots[1].Items.Cast<AggregateItem>().Single().Total.ShouldBe(1);

        w.Apply(w.Mine, "forced");
        await Eventually.UntilAsync(() => Items(sink).Any(i => i.ByState.GetValueOrDefault("alarm") == 1), because: "the list follows changes again", ct: Ct);
        await subscription.DisposeAsync();
    }

    private static List<AggregateItem> Items(LiveTopicTests.RecordingSink sink) =>
        [.. sink.Deltas.SelectMany(d => ((ILiveDeltaBatch)d.Item).Items.Cast<AggregateItem>())];

    /// <summary>A building with two floors: two devices on floor A, one on floor B, all on one server with one tag.</summary>
    private sealed class World
    {
        public World()
        {
            State = new StateFixture();
            State.Types.Add(TestTypes.Door());
            State.Types.Add(TestTypes.Server());
            var building = TestEntities.Location(path: "/b/");
            var floorA = TestEntities.Location(parentId: building.Id, path: "/b/a/", depth: 2);
            var floorB = TestEntities.Location(parentId: building.Id, path: "/b/b/", depth: 2);
            State.Registry.SeedLocation(building);
            State.Registry.SeedLocation(floorA);
            State.Registry.SeedLocation(floorB);
            var server = TestEntities.Server(locationId: building.Id);
            State.Registry.CreateServer(server);
            var tag = TagId.New();
            Mine = Add(floorA.Id, server.Id, tag);
            HiddenA = Add(floorA.Id, server.Id, tag);
            HiddenB = Add(floorB.Id, server.Id, tag);
            Building = new AggregateScope(AggregateScopeKind.Location, building.Id.Value);
            FloorA = new AggregateScope(AggregateScopeKind.Location, floorA.Id.Value);
            FloorB = new AggregateScope(AggregateScopeKind.Location, floorB.Id.Value);
            ServerScope = new AggregateScope(AggregateScopeKind.Server, server.Id.Value);
            TagScope = new AggregateScope(AggregateScopeKind.Tag, tag.Value);
            Site = new AggregateScope(AggregateScopeKind.Site, State.Registry.Site.Id.Value);
            Aggregates = new VisibleAggregates(State.Store, State.Fanout);
        }

        public StateFixture State { get; }

        public VisibleAggregates Aggregates { get; }

        public Device Mine { get; }

        public Device HiddenA { get; }

        public Device HiddenB { get; }

        public AggregateScope Site { get; }

        public AggregateScope Building { get; }

        public AggregateScope FloorA { get; }

        public AggregateScope FloorB { get; }

        public AggregateScope ServerScope { get; }

        public AggregateScope TagScope { get; }

        public AggregateCounts Count(IVisibleScope visible, AggregateScope scope) => Aggregates.GetMany(visible, [scope])[scope];

        public void Apply(Device device, string position) =>
            State.Apply(State.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum(position)));

        public async Task<ILiveSubscription> SubscribeAsync(User user, ILiveSink sink, params AggregateScope[] scopes)
        {
            var filter = JsonSerializer.SerializeToElement(new { scopes = scopes.Select(s => new { kind = s.Kind.ToString(), id = s.Id }) });
            var topic = new AggregatesTopic(Aggregates, State.Store, State.Fanout);
            var subscription = (await topic.CreateAsync(user, filter, null, sink, Ct)).Value;
            await subscription.StartAsync(Ct);
            return subscription;
        }

        private Device Add(LocationId location, ServerId server, TagId tag)
        {
            var device = TestEntities.Door(serverId: server, locationId: location, tags: [tag]);
            State.Registry.CreateDevice(device);
            Apply(device, "closed");
            return device;
        }
    }

    private sealed class Scope(params DeviceId[] devices) : IVisibleScope
    {
        public IReadOnlySet<DeviceId>? Devices { get; } = devices.ToHashSet();

        public bool IsEverything => false;
    }

    private sealed class User(IVisibleScope visible) : ICurrentUser
    {
        private int _failures;

        public IVisibleScope Visible { get; set; } = visible;

        public bool Failing { get; set; }

        public int Failures => Volatile.Read(ref _failures);

        public bool IsAuthenticated => true;

        public UserId UserId => default;

        public SessionId SessionId => default;

        public ClientKind ClientKind => ClientKind.Desktop;

        public bool IsAdministrator => false;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(true);

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct)
        {
            if (Failing)
            {
                Interlocked.Increment(ref _failures);
                throw new InvalidOperationException("The rights cannot be read.");
            }

            return ValueTask.FromResult(Visible);
        }
    }
}
