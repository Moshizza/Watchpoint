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
using Watchpoint.Testing.Identity;
using Watchpoint.Testing.Live;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>The <c>alarms</c> live topic (spec ALM §8, ALM-U-064, ALM-U-065).</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
[Collection(BusyThreads.Name)]
public sealed class LiveTests : AlarmRig
{
    private readonly AlarmsTopic _topic;

    private static readonly UserGroupId _operators = UserGroupId.From(Guid.Parse("00000000-0000-0000-0000-0000000000c1"));
    private static readonly UserId _member = UserId.From(Guid.Parse("00000000-0000-0000-0000-0000000000f1"));
    private readonly FakeUserNames _names = new();

    public LiveTests()
    {
        _granted.Groups[_operators] = [_member];
        _granted.GroupNames = (group, language) => group == _operators ? $"Operators ({language})" : null;
        _topic = new AlarmsTopic(Runtime, Query, Bands, _granted, names: _names, rights: _rights);
    }

    internal AlarmRuntime Runtime => _runtime;

    internal AlarmQuery Query => _query;

    internal PriorityBands Bands => _bands;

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
        _granted.Groups[unknown] = [_member];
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
}
