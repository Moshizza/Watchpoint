using System.Text.Json;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Alarms.Live;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Testing.Live;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>The <c>alarms</c> live topic and popups (spec ALM §8, §14, ALM-U-064…066, ALM-U-117).</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
[Collection(BusyThreads.Name)]
public sealed class LiveTests : AlarmRig
{
    private readonly RecordingNotices _notices = new();
    private readonly AlarmsTopic _topic;

    private static readonly UserGroupId _operators = UserGroupId.From(Guid.Parse("00000000-0000-0000-0000-0000000000c1"));
    private static readonly UserId _member = UserId.From(Guid.Parse("00000000-0000-0000-0000-0000000000f1"));
    private readonly Internal.Actions.AlarmPopupChannel _popups = new();

    public LiveTests() => _topic = new AlarmsTopic(Runtime, Query, Bands, _notices, _popups, new Viewers());

    internal AlarmRuntime Runtime => _runtime;

    internal AlarmQuery Query => _query;

    internal PriorityBands Bands => _bands;

    private sealed class RecordingNotices : IAlarmNoticeSender
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(SessionId Session, NoticeMessage Notice)> _sent = new();

        public IReadOnlyList<(SessionId Session, NoticeMessage Notice)> Sent => [.. _sent];

        public void Clear() => _sent.Clear();

        public void Send(SessionId session, NoticeMessage notice) => _sent.Enqueue((session, notice));
    }

    private sealed class Viewers : IAlarmViewerDirectory
    {
        public AlarmViewer Viewer(UserId user) => new(user == _member ? new HashSet<UserGroupId> { _operators } : []);
    }

    private sealed class User(SessionId session, IVisibleScope? scope = null, UserId? user = null) : ICurrentUser
    {
        public bool IsAuthenticated => true;

        public UserId UserId => user ?? _member;

        public SessionId SessionId => session;

        public ClientKind ClientKind => ClientKind.Web;

        public bool IsAdministrator => true;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(true);

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(scope ?? EverythingScope.Instance);
    }

    private sealed class Sink : ILiveSink
    {
        public List<AlarmDto> Snapshot_ { get; } = [];

        public List<AlarmDto> Deltas { get; } = [];

        public string SubscriptionId => "s";

        public void Snapshot(long sequence, IReadOnlyList<object> items, bool last) => Snapshot_.AddRange(items.Cast<AlarmDto>());

        public void Delta(long sequence, object item, string? coalesceKey) => Deltas.AddRange((item is ILiveDeltaBatch batch ? batch.Items : [item]).Cast<AlarmDto>());

        public void Resync(string reason)
        {
        }
    }

    private async Task<(ILiveSubscription Subscription, Sink Sink)> Subscribe(string filter, IVisibleScope? scope = null, SessionId? session = null, UserId? user = null)
    {
        var sink = new Sink();
        var created = await _topic.CreateAsync(new User(session ?? SessionId.New(), scope, user), JsonDocument.Parse(filter).RootElement, null, sink, TestContext.Current.CancellationToken);
        var subscription = created.Value;
        await subscription.StartAsync(TestContext.Current.CancellationToken);
        return (subscription, sink);
    }

    [Fact]
    public async Task ALM_U_064_Snapshot_then_a_delta_after_every_transition()
    {
        var rule = Load();
        var existing = Raise(rule, Ids.D1);
        var (subscription, sink) = await Subscribe("{}");

        sink.Snapshot_.Select(a => a.Id).ShouldBe([existing.Id.Value]);
        var added = Raise(rule, Ids.D2);
        await _service.AcknowledgeAsync(added.Id, _op, TestContext.Current.CancellationToken);
        await subscription.SettledAsync();

        sink.Deltas.Select(d => (d.Id, d.State)).ShouldBe([(added.Id.Value, "active"), (added.Id.Value, "acknowledged")]);
        sink.Deltas[0].Band.ShouldBe("medium");
        _topic.Coalescable.ShouldBeFalse();
    }

    [Fact]
    public async Task ALM_U_141_Snapshots_and_filter_changes_work_while_alarms_are_raised()
    {
        var rule = Load();
        var open = Raise(rule, Ids.D1);
        var ct = TestContext.Current.CancellationToken;
        using var done = new CancellationTokenSource();
        var worker = Task.Run(() =>
        {
            var lifecycle = _runtime.Partition(open.Partition);
            while (!done.IsCancellationRequested)
            {
                for (var i = 0; i < 100; i++)
                {
                    lifecycle.Load(open with { Id = AlarmId.New(), State = AlarmState.Closed, ClosedAt = _t0 });
                }

                lifecycle.PurgeClosed(_t0.AddSeconds(1));
            }
        }, ct);

        try
        {
            for (var i = 0; i < 300; i++)
            {
                var (subscription, sink) = await Subscribe("{}");
                await subscription.ResyncAsync("test", ct);
                (await subscription.UpdateFilterAsync(JsonDocument.Parse("""{"states":["acknowledged"]}""").RootElement, ct)).IsSuccess.ShouldBeTrue();
                await subscription.SettledAsync();
                await subscription.DisposeAsync();

                sink.Snapshot_.Select(a => a.Id).ShouldBe([open.Id.Value, open.Id.Value]);
                sink.Deltas.Select(d => (d.Id, d.Removed)).ShouldBe([(open.Id.Value, true)]);
            }
        }
        finally
        {
            await done.CancelAsync();
            await worker;
        }
    }

    [Fact]
    public async Task ALM_U_065_An_alarm_leaving_the_filter_is_announced_as_removed()
    {
        var rule = Load();
        var (subscription, sink) = await Subscribe("""{"states":["active"]}""");
        var alarm = Raise(rule, Ids.D1);
        await _service.AcknowledgeAsync(alarm.Id, _op, TestContext.Current.CancellationToken);
        await subscription.SettledAsync();

        sink.Deltas.Select(d => (d.State, d.Removed)).ShouldBe([("active", false), ("acknowledged", true)]);

        var (elsewhere, scoped) = await Subscribe("{}", new Scope(Ids.D3));
        var other = Raise(rule, Ids.D2);
        await _service.AcknowledgeAsync(other.Id, _op, TestContext.Current.CancellationToken);
        await elsewhere.SettledAsync();
        scoped.Deltas.ShouldBeEmpty();
    }

    [Fact]
    public async Task ALM_U_066_Popups_go_to_the_sessions_subscribed_to_the_alarm()
    {
        var popup = Harness.Rule(new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Immediate()), key: "popup") with { Display = new AlarmDisplay(Popup: true) };
        _h.Load(popup);
        _rules.Replace(Internal.Rules.RuleIndex.Build(_h.IndexRules));
        var quiet = Load("quiet");
        var mine = SessionId.New();
        var (seeing, _) = await Subscribe("{}", session: mine);
        var (elsewhere, _) = await Subscribe("{}", new Scope(Ids.D3));

        Raise(quiet, Ids.D1);
        await Task.WhenAll(seeing.SettledAsync(), elsewhere.SettledAsync());
        _notices.Sent.ShouldBeEmpty();
        var alarm = Raise(popup, Ids.D1);
        await Task.WhenAll(seeing.SettledAsync(), elsewhere.SettledAsync());

        var (session, notice) = _notices.Sent.Single();
        session.ShouldBe(mine);
        notice.Code.ShouldBe("alarm.popup");
        notice.Args["alarmId"].ShouldBe(alarm.Id.Value.ToString("N"));
    }

    [Fact]
    public async Task ALM_U_117_Action_Popup()
    {
        var rule = Load("popup.action");
        var member = SessionId.New();
        var other = SessionId.New();
        var elsewhere = SessionId.New();
        var (first, _) = await Subscribe("{}", session: member);
        var (second, _) = await Subscribe("{}", session: other, user: UserId.New());
        var (third, _) = await Subscribe("{}", new Scope(Ids.D3), session: elsewhere);
        var alarm = Raise(rule, Ids.D1);
        await Task.WhenAll(first.SettledAsync(), second.SettledAsync(), third.SettledAsync());
        _notices.Sent.ShouldBeEmpty("the rule's display asks for no popup");
        var handler = new Internal.Actions.PopupActionHandler(_popups);

        // To the members of the groups among the sessions that see the alarm.
        var groups = new AlarmActionSpec(AlarmActionOn.Raised, AlarmActionKind.Popup, JsonDocument.Parse($$"""{ "userGroups": ["{{_operators.Value}}"] }""").RootElement);
        (await handler.ExecuteAsync(new Internal.Actions.AlarmActionRequest(alarm, rule, groups, 0), TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
        var (session, notice) = _notices.Sent.ShouldHaveSingleItem();
        session.ShouldBe(member);
        notice.Code.ShouldBe("alarm.popup");
        notice.Args["alarmId"].ShouldBe(alarm.Id.Value.ToString("N"));
        notice.Args["priority"].ShouldBe("400");

        // No groups: everyone who sees the alarm.
        _notices.Clear();
        var everyone = new AlarmActionSpec(AlarmActionOn.Raised, AlarmActionKind.Popup, JsonDocument.Parse("{}").RootElement);
        (await handler.ExecuteAsync(new Internal.Actions.AlarmActionRequest(alarm, rule, everyone, 0), TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
        _notices.Sent.Select(n => n.Session).ShouldBe([member, other], ignoreOrder: true);
    }
}
