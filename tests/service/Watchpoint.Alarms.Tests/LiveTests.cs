using System.Text.Json;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Alarms.Live;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Identity;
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
    private readonly FakeUserNames _names = new();

    public LiveTests() => _topic = new AlarmsTopic(Runtime, Query, Bands, _notices, _popups, new Viewers(), names: _names, rights: _rights);

    internal AlarmRuntime Runtime => _runtime;

    internal AlarmQuery Query => _query;

    internal PriorityBands Bands => _bands;

    private sealed class RecordingNotices : IAlarmNoticeSender
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(SessionId Session, NoticeMessage Notice)> _sent = new();

        public IReadOnlyList<(SessionId Session, NoticeMessage Notice)> Sent => [.. _sent];

        public void Clear() => _sent.Clear();

        public SessionId? Unreachable { get; set; }

        public void Send(SessionId session, NoticeMessage notice)
        {
            if (session == Unreachable)
            {
                throw new InvalidOperationException("closed");
            }

            _sent.Enqueue((session, notice));
        }
    }

    private sealed class Viewers : IAlarmViewerDirectory
    {
        public AlarmViewer Viewer(UserId user) => new(user == _member ? new HashSet<UserGroupId> { _operators } : []);

        public string? GroupName(UserGroupId group, string language) => group == _operators ? $"Operators ({language})" : null;
    }

    private sealed class User(SessionId session, IVisibleScope? scope = null, UserId? user = null, ChangingScope? changing = null) : ICurrentUser
    {
        public bool IsAuthenticated => true;

        public UserId UserId => user ?? _member;

        public SessionId SessionId => session;

        public ClientKind ClientKind => ClientKind.Web;

        public bool IsAdministrator => true;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(true);

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) => changing?.Failure is { } failure ? ValueTask.FromException<IVisibleScope>(failure) : ValueTask.FromResult(changing?.Current ?? scope ?? EverythingScope.Instance);
    }

    private sealed class ChangingScope
    {
        public required IVisibleScope Current { get; set; }

        public Exception? Failure { get; set; }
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
    public async Task ALM_U_239_An_alarm_says_whether_the_reader_may_acknowledge_it()
    {
        var rule = Load();
        var (mine, other) = (Raise(rule, Ids.D1), Raise(rule, Ids.D2));
        _granted.Grants = (user, permission, alarm) => new AlarmRight(user == _member && permission == AlarmPermissions.Acknowledge && alarm.Source.Device == Ids.D1);

        var (subscription, sink) = await Subscribe("{}");
        sink.Snapshot_.Where(a => a.MayAcknowledge).Select(a => a.Id).ShouldBe([mine.Id.Value]);

        // The next change says it as it is then; what leaves the list says nothing.
        _granted.Grants = (_, _, alarm) => new AlarmRight(alarm.Source.Device == Ids.D2);
        (await _service.CommentAsync(other.Id, _op, "seen", null, TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
        await subscription.SettledAsync();
        (sink.Deltas[^1].Id, sink.Deltas[^1].MayAcknowledge).ShouldBe((other.Id.Value, true));
    }

    [Fact]
    public async Task ALM_U_188_An_alarm_carries_the_names_of_who_acknowledged_and_owns_it()
    {
        var ct = TestContext.Current.CancellationToken;
        _names.Set(_op.User!.Value, "Olga Operator");
        _names.Set(_member, "Mona Member");
        var alarm = Raise(Load(), Ids.D1);
        var (subscription, sink) = await Subscribe("{}");
        (sink.Snapshot_.Single().AcknowledgedByName, sink.Snapshot_.Single().OwnerUserName).ShouldBe((null, null));

        (await _service.AcknowledgeAsync(alarm.Id, _op, ct)).IsSuccess.ShouldBeTrue();
        (await _service.TransferAsync(alarm.Id, _op, new AlarmOwner(_member, null), null, ct)).IsSuccess.ShouldBeTrue();
        await subscription.SettledAsync();
        (sink.Deltas[^1].AcknowledgedByName, sink.Deltas[^1].OwnerUser, sink.Deltas[^1].OwnerUserName).ShouldBe(("Olga Operator", _member.Value, "Mona Member"));

        // Renamed or deleted: the next answer says it as it is now; the id of a deleted user has no name.
        _names.Set(_op.User!.Value, "Olga Renamed");
        _names.Set(_member, null);
        var again = _topic.Dto(_query.Get(alarm.Id).Value, "en");
        (again.AcknowledgedByName, again.OwnerUser, again.OwnerUserName).ShouldBe(("Olga Renamed", _member.Value, null));

        // A group, in the reader's language; an unknown one has no name.
        var unknown = UserGroupId.New();
        _granted.Groups[_operators] = _granted.Groups[unknown] = [_member];
        (await _service.TransferAsync(alarm.Id, _op, new AlarmOwner(null, _operators), null, ct)).IsSuccess.ShouldBeTrue();
        await subscription.SettledAsync();
        (sink.Deltas[^1].OwnerGroup, sink.Deltas[^1].OwnerGroupName).ShouldBe((_operators.Value, "Operators (en)"));
        _topic.Dto(_query.Get(alarm.Id).Value, "fr").OwnerGroupName.ShouldBe("Operators (fr)");
        (await _service.TransferAsync(alarm.Id, _op, new AlarmOwner(null, unknown), null, ct)).IsSuccess.ShouldBeTrue();
        _topic.Dto(_query.Get(alarm.Id).Value, "en").OwnerGroupName.ShouldBeNull();
    }

    [Fact]
    public void ALM_U_186_The_record_of_a_transition_holds_the_workstation_of_the_session()
    {
        var alarm = Raise(Load(), Ids.D1);
        AlarmTransition By(AlarmActor actor) => new("alarm.acknowledged", alarm, actor, _t0, null);

        AlarmRecordCodec.Body(By(_op with { WorkstationId = "WKS-7" })).Actor!.Workstation.ShouldBe("WKS-7");
        AlarmRecordCodec.Body(By(_op)).Actor!.Workstation.ShouldBeNull();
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
        await Subscribe("{}", session: mine);
        await Subscribe("{}", new Scope(Ids.D3));

        Raise(quiet, Ids.D1);
        await Eventually.UntilAsync(() => _topic.PopupsSent, ct: TestContext.Current.CancellationToken);
        _notices.Sent.ShouldBeEmpty();
        var alarm = Raise(popup, Ids.D1);
        await Eventually.UntilAsync(() => _topic.PopupsSent, ct: TestContext.Current.CancellationToken);

        var (session, notice) = _notices.Sent.Single();
        session.ShouldBe(mine);
        notice.Code.ShouldBe("alarm.popup");
        notice.Args["alarmId"].ShouldBe(alarm.Id.Value.ToString("N"));
    }

    [Fact]
    public async Task ALM_U_156_Each_popup_goes_out_once_when_a_subscriber_falls_behind_or_resyncs()
    {
        const int Alarms = 11_000; // More than a subscription may be behind (API §8.4): it gets a fresh snapshot instead of the deltas.
        var ct = TestContext.Current.CancellationToken;
        var popup = Harness.Rule(new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Immediate()), key: "popup") with { Display = new AlarmDisplay(Popup: true) };
        _h.Load(popup);
        _rules.Replace(Internal.Rules.RuleIndex.Build(_h.IndexRules));
        var template = Raise(popup, Ids.D1);
        var session = SessionId.New();
        var client = new LiveClientModel(i => ((AlarmDto)i).Id.ToString(), i => ((AlarmDto)i).Removed);
        var slow = (await _topic.CreateAsync(new User(session), JsonDocument.Parse("{}").RootElement, null, client, ct)).Value;
        await slow.StartAsync(ct);
        var (second, _) = await Subscribe("{}", session: session); // The same session twice: still one popup.

        using var held = client.HoldNextDelta();
        var raised = new List<Guid>();
        for (var i = 0; i < Alarms; i++)
        {
            var alarm = template with { Id = AlarmId.New() };
            raised.Add(alarm.Id.Value);
            _runtime.Partition(alarm.Partition).Load(alarm);
            var emitted = new List<LogEnvelope>();
            _runtime.Publish(new FakeEmitter(alarm.Partition, _t0, emitted), [new AlarmTransition("alarm.raised", alarm, AlarmActor.System, _t0)]);
            _runtime.Written(alarm.Partition, emitted.Single());
        }

        await second.ResyncAsync("test", ct);
        held.Release();
        await slow.SettledAsync();
        await Eventually.UntilAsync(() => _topic.PopupsSent, ct: ct);

        _notices.Sent.Select(n => Guid.Parse(n.Notice.Args["alarmId"])).ShouldBe(raised);
        client.View.Count.ShouldBe(Alarms + 1, "the fresh snapshot holds what the deltas did not bring");
        await slow.DisposeAsync();
        await second.DisposeAsync();
    }

    [Fact]
    public async Task ALM_U_158_A_session_that_fails_does_not_keep_the_popup_from_the_others()
    {
        var ct = TestContext.Current.CancellationToken;
        var popup = Harness.Rule(new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Immediate()), key: "popup") with { Display = new AlarmDisplay(Popup: true) };
        _h.Load(popup);
        _rules.Replace(Internal.Rules.RuleIndex.Build(_h.IndexRules));
        var scope = new ChangingScope { Current = EverythingScope.Instance };
        var (unreadable, unreachable, healthy) = (SessionId.New(), SessionId.New(), SessionId.New());
        var failing = (await _topic.CreateAsync(new User(unreadable, changing: scope), JsonDocument.Parse("{}").RootElement, null, new Sink(), ct)).Value;
        await failing.StartAsync(ct);
        await Subscribe("{}", session: unreachable);
        await Subscribe("{}", session: healthy);
        scope.Failure = new TaskCanceledException("timeout");
        _notices.Unreachable = unreachable;

        Raise(popup, Ids.D1);

        await Eventually.UntilAsync(() => _topic.PopupsSent, ct: ct);
        _notices.Sent.Select(n => n.Session).ShouldBe([unreadable, healthy], ignoreOrder: true);
        scope.Failure = null;
        await failing.DisposeAsync();
    }

    [Fact]
    public async Task ALM_U_157_A_right_taken_away_stops_the_changes_already_queued()
    {
        var ct = TestContext.Current.CancellationToken;
        var rule = Load();
        var scope = new ChangingScope { Current = new Scope(Ids.D1, Ids.D2) };
        var client = new LiveClientModel(i => ((AlarmDto)i).Id.ToString(), i => ((AlarmDto)i).Removed);
        await using var subscription = (await _topic.CreateAsync(new User(SessionId.New(), changing: scope), JsonDocument.Parse("{}").RootElement, null, client, ct)).Value;
        await subscription.StartAsync(ct);

        using var held = client.HoldNextDelta();
        var seen = Raise(rule, Ids.D1);
        await held.ReachedAsync();
        Raise(rule, Ids.D2);
        scope.Current = new Scope(Ids.D1);
        held.Release();

        await subscription.SettledAsync();
        client.View.Keys.ShouldBe([seen.Id.Value.ToString()]);
        await subscription.ResyncAsync("rightsChanged", ct);
        client.View.Keys.ShouldBe([seen.Id.Value.ToString()]);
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
        await Eventually.UntilAsync(() => _topic.PopupsSent, ct: TestContext.Current.CancellationToken);
        _notices.Sent.ShouldBeEmpty("the rule's display asks for no popup");
        var handler = new Internal.Actions.PopupActionHandler(_popups);

        // To the members of the groups among the sessions that see the alarm.
        var groups = new AlarmActionSpec(AlarmActionOn.Raised, AlarmActionKind.Popup, JsonDocument.Parse($$"""{ "userGroups": ["{{_operators.Value}}"] }""").RootElement);
        (await handler.ExecuteAsync(new Internal.Actions.AlarmActionRequest(alarm, rule, groups, 0, alarm.RaisedAt), TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
        var (session, notice) = _notices.Sent.ShouldHaveSingleItem();
        session.ShouldBe(member);
        notice.Code.ShouldBe("alarm.popup");
        notice.Args["alarmId"].ShouldBe(alarm.Id.Value.ToString("N"));
        notice.Args["priority"].ShouldBe("400");

        // No groups: everyone who sees the alarm.
        _notices.Clear();
        var everyone = new AlarmActionSpec(AlarmActionOn.Raised, AlarmActionKind.Popup, JsonDocument.Parse("{}").RootElement);
        (await handler.ExecuteAsync(new Internal.Actions.AlarmActionRequest(alarm, rule, everyone, 0, alarm.RaisedAt), TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
        _notices.Sent.Select(n => n.Session).ShouldBe([member, other], ignoreOrder: true);
    }

    [Fact]
    public async Task ALM_U_194_Popups_reach_the_sessions_of_every_node_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var groups = new AlarmActionSpec(AlarmActionOn.Raised, AlarmActionKind.Popup, JsonDocument.Parse($$"""{ "userGroups": ["{{_operators.Value}}"] }""").RootElement);
        var rule = Use(Harness.Rule(new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Immediate()), key: "popup") with { Actions = [groups] });
        var member = SessionId.New();
        var (first, _) = await Subscribe("{}", session: member);
        var (second, _) = await Subscribe("{}", session: SessionId.New(), user: UserId.New());

        // The node that runs the partition writes the outcome of the action.
        var written = new List<LogEnvelope>();
        var owner = new AlarmRuntime(_rules, new AlarmRecordCodec(_runtime.Registry), _runtime.Registry);
        var emitter = new FakeEmitter(Partitioning.Of(Ids.D1), _t0, written);
        owner.Handle(emitter, [new AlarmRequest.Raise(rule.Id, Ids.D1, _t0, false, 400, "event")]);
        var alarm = owner.Partition(emitter.Partition).All.Single();
        Dictionary<string, object?> Outcome(string outcome, int action = 0) => new() { ["action"] = action, ["on"] = "raised", ["kind"] = "popup", ["outcome"] = outcome };
        owner.RecordAction(emitter, alarm, Outcome("failed"), 1);
        owner.RecordAction(emitter, alarm, Outcome("succeeded", action: 7), 2);
        owner.RecordAction(emitter, alarm, Outcome("succeeded"), 3);

        var sequence = 0;
        foreach (var record in written)
        {
            _runtime.Follow(emitter.Partition, new LogRecord(++sequence, record));
        }

        await Eventually.UntilAsync(() => _notices.Sent.Count > 0, ct: ct);
        await Task.WhenAll(first.SettledAsync(), second.SettledAsync());
        await Eventually.UntilAsync(() => _topic.PopupsSent, ct: ct);
        var (session, notice) = _notices.Sent.ShouldHaveSingleItem();
        session.ShouldBe(member);
        notice.Args["alarmId"].ShouldBe(alarm.Id.Value.ToString("N"));

        // One this node showed itself, whose record it reads back because the partition went meanwhile: not a second time.
        _notices.Clear();
        var own = new List<LogEnvelope>();
        _runtime.RecordAction(new FakeEmitter(emitter.Partition, _t0.AddSeconds(1), own), alarm, Outcome("succeeded"), 4);
        _runtime.Follow(emitter.Partition, new LogRecord(++sequence, own.Single()));
        _runtime.Follow(emitter.Partition, new LogRecord(++sequence, written[^1] with { Id = Guid.NewGuid() }));
        await Eventually.UntilAsync(() => _notices.Sent.Count > 0, ct: ct);
        await first.SettledAsync();
        _notices.Sent.Count.ShouldBe(1, "only the one of the other node");
    }

    [Fact]
    public async Task ALM_U_180_Action_Popup_does_not_reach_a_session_whose_right_has_just_ended()
    {
        var ct = TestContext.Current.CancellationToken;
        var rule = Load("popup.action");
        var scope = new ChangingScope { Current = EverythingScope.Instance };
        var session = SessionId.New();
        await using var subscription = (await _topic.CreateAsync(new User(session, changing: scope), JsonDocument.Parse("{}").RootElement, null, new Sink(), ct)).Value;
        await subscription.StartAsync(ct);
        var alarm = Raise(rule, Ids.D1);
        await subscription.SettledAsync();

        // The right ends by its schedule: nothing is told to the subscription before the popup.
        scope.Current = new Scope(Ids.D3);
        var everyone = new AlarmActionSpec(AlarmActionOn.Raised, AlarmActionKind.Popup, JsonDocument.Parse("{}").RootElement);
        await new Internal.Actions.PopupActionHandler(_popups).ExecuteAsync(new Internal.Actions.AlarmActionRequest(alarm, rule, everyone, 0, alarm.RaisedAt), ct);

        _notices.Sent.ShouldBeEmpty();
    }
}
