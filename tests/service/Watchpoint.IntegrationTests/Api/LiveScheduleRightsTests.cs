using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NodaTime;
using Shouldly;
using System.Diagnostics.Metrics;
using System.Threading.Channels;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Api.Internal.Live;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Adapters;
using Watchpoint.Rights.Internal.Evaluation;
using Watchpoint.Rights.Tests;
using Watchpoint.Scheduling;
using Watchpoint.State.Contracts;
using Watchpoint.State.Internal;
using Watchpoint.State.Live;
using Watchpoint.Testing.Async;
using Xunit;
using CurrentUser = Watchpoint.Api.Internal.Auth.CurrentUser;

namespace Watchpoint.IntegrationTests.Api;

/// <summary>
/// An open list keeps its scope when a right begins or ends by its schedule (API §8.6): the real evaluator, its watch on the
/// clock and a live connection, without any change of data.
/// </summary>
public sealed class LiveScheduleRightsTests
{
    private const string View = RegistryEndpoints.ViewPermission;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task API_U_080_Devices_follow_a_schedule_that_ends_and_one_that_begins()
    {
        await using var h = await Live.StartAsync("devices", r => new DevicesTopic(r.Registry, r, r, new PersonalData(r.Rights.Types)));
        await h.SubscribeAsync($$$"""{"ids":["{{{h.Rights.DoorA1.Value}}}","{{{h.Rights.CameraA.Value}}}"]}""");
        h.Asked.ShouldBe([h.Rights.CameraA.Value]);

        h.Rights.Time.Advance(TimeSpan.FromHours(1)); // 13:00, the shift begins
        await h.UntilSnapshotsAsync(2);
        h.Asked.ShouldBe([h.Rights.DoorA1.Value, h.Rights.CameraA.Value], ignoreOrder: true);

        h.Rights.Time.Advance(TimeSpan.FromHours(5)); // 18:00, it ends
        await h.UntilSnapshotsAsync(3);
        h.Asked.ShouldBe([h.Rights.CameraA.Value]);
        h.Client.Resyncs.ShouldBe(["rightsChanged", "rightsChanged"]);
    }

    [Fact]
    public async Task API_U_081_Aggregates_are_counted_anew_when_the_schedule_takes_the_last_right()
    {
        await using var h = await Live.StartAsync("aggregates", r => new AggregatesTopic(new VisibleAggregates(r, r), r, r), alwaysCamera: false, from: 8);
        await h.SubscribeAsync("""{"scopes":[]}""");

        h.Rights.Time.Advance(TimeSpan.FromHours(6)); // 18:00, nothing is left
        await h.UntilSnapshotsAsync(2);

        h.Client.Resyncs.ShouldBe(["rightsChanged"]);
    }

    [Fact]
    public async Task API_U_082_Aggregates_resync_when_a_schedule_begins()
    {
        await using var h = await Live.StartAsync("aggregates", r => new AggregatesTopic(new VisibleAggregates(r, r), r, r));
        await h.SubscribeAsync("""{"scopes":[]}""");

        h.Rights.Time.Advance(TimeSpan.FromHours(1));
        await h.UntilSnapshotsAsync(2);

        h.Client.Resyncs.ShouldBe(["rightsChanged"]);
    }

    [Fact]
    public async Task RGT_U_125_The_moment_follows_the_time_zone_across_the_change_to_summer_time()
    {
        // 08:00 to 18:00 in Paris, every day; the clocks go forward in the night of 29 March 2026.
        var calendars = new CalendarService(NullLogger<CalendarService>.Instance);
        var day = new[] { new TimeRange(new LocalTime(8, 0), new LocalTime(18, 0)) };
        calendars.Upsert(new Calendar(CalendarId.New(), "office", LocalizedName.Of("Office"), "Europe/Paris",
            Enum.GetValues<IsoDayOfWeek>().Where(d => d != IsoDayOfWeek.None).ToDictionary(d => d, d => (IReadOnlyList<TimeRange>)day),
            [], [], null, null, 1)).IsSuccess.ShouldBeTrue();
        using var h = new Harness();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 3, 28, 12, 0, 0, TimeSpan.Zero));
        using var evaluator = new RightsEvaluator(h.Store, h.Users, h.Catalogue, h.Registry, h.Types, new Calendars(calendars), time, [], h.Sink,
            NullLogger<RightsEvaluator>.Instance);
        var user = h.NewUser();
        await h.Give(user, Harness.Grant(user, View, schedule: "office"));
        evaluator.WatchSchedules();

        ToldAt(new DateTimeOffset(2026, 3, 28, 17, 0, 0, TimeSpan.Zero), 1); // 18:00 in winter time
        ToldAt(new DateTimeOffset(2026, 3, 29, 6, 0, 0, TimeSpan.Zero), 2); // 08:00 in summer time
        ToldAt(new DateTimeOffset(2026, 3, 29, 16, 0, 0, TimeSpan.Zero), 3);

        void ToldAt(DateTimeOffset moment, int calls)
        {
            time.Advance(moment - time.GetUtcNow() - TimeSpan.FromSeconds(1));
            h.Sink.Calls.Count.ShouldBe(calls - 1);
            time.Advance(TimeSpan.FromSeconds(1));
            h.Sink.Calls.Count.ShouldBe(calls);
        }
    }

    private sealed class Calendars(CalendarService service) : IRightsCalendars
    {
        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public bool Exists(string calendarKey) => service.Get(calendarKey).IsSuccess;

        public bool IsActive(string calendarKey, DateTimeOffset instant) => service.IsActive(calendarKey, instant);

        public DateTimeOffset? NextTransition(string calendarKey, DateTimeOffset after) => service.NextTransition(calendarKey, after);
    }

    /// <summary>A user with a camera always (optionally) and a door during the shift, on a live connection; it starts at noon.</summary>
    private sealed class Live : IStateReader, IStateChangeFeed, IScopeMembers, IAsyncDisposable
    {
        private readonly ServiceProvider _services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        private readonly LiveMetrics _metrics;
        private readonly string _topic;
        private LiveConnection _connection = null!;
        private volatile Guid[] _asked = [];

        private Live(string topic)
        {
            _topic = topic;
            _metrics = new LiveMetrics(_services.GetRequiredService<IMeterFactory>());
            Rights = new Harness();
            var options = new LiveOptions();
            Connections = new LiveConnections(options, _metrics);
            Evaluator = new RightsEvaluator(Rights.Store, Rights.Users, Rights.Catalogue, Rights.Registry, Rights.Types, Rights.Calendars, Rights.Time, [],
                new ToHub(Connections), NullLogger<RightsEvaluator>.Instance);
        }

        public Harness Rights { get; }

        public FakeRegistry Registry => Rights.Registry;

        public RightsEvaluator Evaluator { get; }

        public LiveConnections Connections { get; }

        public RecordingClient Client { get; } = new();

        /// <summary>Gets the devices the last snapshot read.</summary>
        public Guid[] Asked => _asked;

        public static async Task<Live> StartAsync(string name, Func<Live, ILiveTopic> create, bool alwaysCamera = true, int from = 13)
        {
            var h = new Live(name);
            h.Rights.Calendars.Daily("shift", from, 18);
            var user = h.Rights.NewUser();
            var shift = Harness.Grant(user, View, new GrantScope(Devices: [h.Rights.DoorA1]), "shift");
            RightGrant[] grants = alwaysCamera ? [Harness.Grant(user, View, new GrantScope(Devices: [h.Rights.CameraA])), shift] : [shift];
            await h.Rights.Give(user, grants);
            h.Evaluator.WatchSchedules();

            var time = h.Rights.Time;
            var claims = new AccessTokenClaims(user, SessionId.New(), ClientKind.Desktop, null, false, "en", "urn:test", "watchpoint",
                time.GetUtcNow(), time.GetUtcNow().AddDays(1), "jti");
            var current = CurrentUser.Of(new PermissionEvaluatorAdapter(h.Evaluator, time), claims);
            var topic = create(h);
            h._connection = new LiveConnection("c1", current, claims.ExpiresAt, h.Client, () => { },
                new LiveDependencies(new Dictionary<string, ILiveTopic> { [topic.Name] = topic }, new LiveOptions(), time, new Sessions(), NullLogger.Instance, h._metrics, "epoch"));
            h._connection.Start();
            h.Connections.TryAdd(h._connection).ShouldBeTrue();
            return h;
        }

        public async Task SubscribeAsync(string filter)
        {
            (await _connection.SubscribeAsync(new SubscriptionRequest(_topic, filter, null, "s1", null), Ct)).Error.ShouldBeNull();
            await UntilSnapshotsAsync(1);
        }

        public Task UntilSnapshotsAsync(int count) => Eventually.UntilAsync(() => Client.Snapshots >= count, because: $"snapshot {count}", ct: Ct);

        public async ValueTask DisposeAsync()
        {
            await _connection.DisposeAsync();
            Evaluator.Dispose();
            Rights.Dispose();
            _metrics.Dispose();
            await _services.DisposeAsync();
        }

        Result<DeviceState> IStateReader.Get(Guid entityId) => Error.NotFound("state.entity.not_found");

        IReadOnlyList<DeviceState> IStateReader.GetMany(IReadOnlyCollection<Guid> entityIds)
        {
            _asked = [.. entityIds];
            return [];
        }

        Result<Page<DeviceState>> IStateReader.Query(StateQuery query, PageRequest page) => throw new NotSupportedException();

        long IStateReader.CurrentSequence => 0;

        IStateChangeListener IStateChangeFeed.Subscribe(string name, int capacity) => new Listener();

        IReadOnlyList<StateChange>? IStateChangeFeed.GetChangesSince(long sequence, int max) => null;

        long IStateChangeFeed.LastSequence => 0;

        AggregateCounts IAggregateReader.Get(AggregateScope scope) => throw new NotSupportedException();

        IReadOnlyDictionary<AggregateScope, AggregateCounts> IAggregateReader.GetMany(IReadOnlyCollection<AggregateScope> scopes) =>
            new Dictionary<AggregateScope, AggregateCounts>();

        long IScopeMembers.MembershipStamp => 0;

        bool IScopeMembers.TryGetScopes(Guid id, out IReadOnlyList<AggregateScope> scopes)
        {
            scopes = [];
            return false;
        }

        bool IScopeMembers.TryGetState(Guid id, out OverallState state)
        {
            state = default;
            return false;
        }
    }

    private sealed class ToHub(ILiveHubControl hub) : IRightsChangedSink
    {
        public void RightsChanged(IReadOnlyCollection<UserId> users)
        {
            foreach (var user in users)
            {
                hub.RightsChanged(user);
            }
        }
    }

    private sealed class Listener : IStateChangeListener
    {
        private readonly Channel<StateChange> _changes = Channel.CreateUnbounded<StateChange>();

        public ChannelReader<StateChange> Changes => _changes.Reader;

        public bool Overflowed => false;

        public void Dispose() => _changes.Writer.TryComplete();
    }

    private sealed class Sessions : ISessionRegistry
    {
        public bool IsRevoked(SessionId id) => false;

        public void Touch(SessionId id)
        {
        }

        public IReadOnlyList<Session> ListActive(SessionQuery query) => [];

        public Task<Result<Session>> GetAsync(SessionId id, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> RevokeAsync(SessionId id, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RevokeAllAsync(UserId user, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RevokeWhereAsync(Func<Session, bool> predicate, string reason, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class RecordingClient : ILiveHubClient
    {
        private readonly List<object> _messages = [];

        public int Snapshots
        {
            get
            {
                lock (_messages)
                {
                    return _messages.OfType<SnapshotMessage>().Count();
                }
            }
        }

        public IReadOnlyList<string> Resyncs
        {
            get
            {
                lock (_messages)
                {
                    return [.. _messages.OfType<ResyncMessage>().Select(m => m.Reason)];
                }
            }
        }

        public Task Snapshot(SnapshotMessage message) => Add(message);

        public Task Delta(DeltaMessage message) => Add(message);

        public Task Resync(ResyncMessage message) => Add(message);

        public Task Notice(NoticeMessage message) => Add(message);

        public Task Closing(ClosingMessage message) => Add(message);

        private Task Add(object message)
        {
            lock (_messages)
            {
                _messages.Add(message);
            }

            return Task.CompletedTask;
        }
    }
}
