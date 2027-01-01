using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>Actions of people on alarms whose partition another node may run (spec ALM §7.3, PIP §8.3).</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class OperationTests : AlarmRig
{
    private static readonly string[] _list = ["a", "b"];

    private readonly FakeTimeProvider _time = new(_t0);
    private readonly FakeOperations _operations;
    private readonly AlarmService _alarms;

    public OperationTests()
    {
        _operations = new FakeOperations(new AlarmActionHandler(_runtime, _rights, _time), _partitions);
        _alarms = new AlarmService(_runtime, _operations, _rights, _time);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ALM_U_202_The_answer_to_an_action_another_node_did_waits_until_this_node_shows_it()
    {
        var alarm = Raise(Load(), Ids.D1);
        _operations.Elsewhere = _ => true;

        var call = _alarms.AcknowledgeAsync(alarm.Id, _op, Ct);
        call.IsCompleted.ShouldBeFalse();
        _runtime.Follow(alarm.Partition, new LogRecord(1, _partitions.Records[^1]));
        (await call).IsSuccess.ShouldBeTrue();

        // Without its record, not longer than two seconds; a refusal has none and does not wait.
        call = _alarms.CommentAsync(alarm.Id, _op, "seen", null, Ct);
        _time.Advance(AlarmService.ShownWithin - TimeSpan.FromMilliseconds(1));
        call.IsCompleted.ShouldBeFalse();
        _time.Advance(TimeSpan.FromMilliseconds(1));
        (await call).IsSuccess.ShouldBeTrue();
        (await _alarms.AcknowledgeAsync(alarm.Id, _op, Ct)).Error.Code.Value.ShouldBe(AlarmErrors.AlreadyAcknowledged);
    }

    [Fact]
    public async Task ALM_U_203_An_action_that_was_not_confirmed_and_is_asked_again_is_done_once()
    {
        var alarm = Raise(Load(), Ids.D1);
        var before = _partitions.Records.Count;
        var actor = _op with { Request = Guid.NewGuid() };
        _operations.LosesAnswer = _ => true;
        (await _alarms.CommentAsync(alarm.Id, actor, "door is open", null, Ct)).Error.ShouldSatisfyAllConditions(
            e => e.Code.Value.ShouldBe(PipelineErrors.OperationNotConfirmedCode),
            e => e.Kind.ShouldBe(ErrorKind.Unavailable));

        _operations.LosesAnswer = _ => false;
        (await _alarms.CommentAsync(alarm.Id, actor, "door is open", null, Ct)).IsSuccess.ShouldBeTrue();
        _partitions.Records.Count.ShouldBe(before + 1);

        // Another request says it a second time, and another text under the same id is not taken for done.
        (await _alarms.CommentAsync(alarm.Id, _op, "door is open", null, Ct)).IsSuccess.ShouldBeTrue();
        (await _alarms.CommentAsync(alarm.Id, actor, "door is shut", null, Ct)).IsSuccess.ShouldBeTrue();
        _partitions.Records.Count.ShouldBe(before + 3);
    }

    [Fact]
    public async Task ALM_U_204_A_batch_is_one_operation_per_partition_and_says_which_alarms_failed()
    {
        var rule = Load();
        var a = Raise(rule, Ids.D1);
        var b = Raise(rule, Ids.D2);
        a.Partition.ShouldNotBe(b.Partition);
        var acknowledged = Raise(Load("other"), Ids.D1);
        (await _alarms.AcknowledgeAsync(acknowledged.Id, _op, Ct)).IsSuccess.ShouldBeTrue();
        _operations.Asked.Clear();
        _operations.LosesAnswer = p => p == b.Partition;

        var result = (await _alarms.AcknowledgeManyAsync([b.Id, a.Id, acknowledged.Id], _op, Ct)).Value;

        result.Items.Select(i => (i.Id, i.Error?.Code.Value)).ShouldBe(
            [(b.Id, PipelineErrors.OperationNotConfirmedCode), (a.Id, null), (acknowledged.Id, AlarmErrors.AlreadyAcknowledged)]);
        _operations.Asked.Select(o => o.Partition).Order().ShouldBe(new[] { a.Partition, b.Partition }.Order());

        // The same request again: what the first one did counts as done, what somebody else did does not.
        var c = Raise(Load("third"), Ids.D1);
        var d = Raise(Load("fourth"), Ids.D2);
        var other = Raise(Load("fifth"), Ids.D1);
        (await _alarms.AcknowledgeAsync(other.Id, _op with { User = UserId.New() }, Ct)).IsSuccess.ShouldBeTrue();
        var actor = _op with { Request = Guid.NewGuid() };
        (await _alarms.AcknowledgeManyAsync([c.Id, d.Id, other.Id], actor, Ct)).Value.Items.Select(i => i.Error?.Code.Value)
            .ShouldBe([null, PipelineErrors.OperationNotConfirmedCode, AlarmErrors.AlreadyAcknowledged]);
        _operations.LosesAnswer = _ => false;
        (await _alarms.AcknowledgeManyAsync([c.Id, d.Id, other.Id], actor, Ct)).Value.Items.Select(i => i.Error?.Code.Value)
            .ShouldBe([null, null, AlarmErrors.AlreadyAcknowledged]);
    }

    [Fact]
    public async Task ALM_U_205_A_refusal_of_the_owner_reaches_the_person_unchanged()
    {
        var alarm = Raise(Load(), Ids.D1);
        (await _alarms.AcknowledgeAsync(alarm.Id, _op, Ct)).IsSuccess.ShouldBeTrue();

        var refused = (await _alarms.AcknowledgeAsync(alarm.Id, _op, Ct)).Error;
        (refused.Kind, refused.Args["by"], refused.Args["at"]).ShouldBe((ErrorKind.Conflict, _op.User.ToString(), "2026-01-01T12:00:00.000Z"));
        var invalid = (await _alarms.CommentAsync(alarm.Id, _op, " ", null, Ct)).Error;
        (invalid.Kind, invalid.FieldErrors.Single().Path).ShouldBe((ErrorKind.Validation, "/text"));

        var error = Error.Create(ErrorKind.Unprocessable, "alarms.test", ("text", "a \"quoted\" é"), ("whole", 7), ("part", 1.5m), ("yes", true), ("none", null), ("list", _list));
        var travelled = OperationError.From(error).ToError();
        travelled.Args["list"].ShouldBeOfType<string[]>().ShouldBe(_list);
        foreach (var (name, value) in new (string, object?)[] { ("text", "a \"quoted\" é"), ("whole", 7L), ("part", 1.5m), ("yes", true), ("none", null) })
        {
            travelled.Args[name].ShouldBe(value, name);
        }
    }

    [Fact]
    public async Task ALM_U_288_An_action_whose_record_the_log_refused_is_not_shown_as_done()
    {
        var rule = Load();
        var alarm = Raise(rule, Ids.D1);
        var other = Raise(Load("other"), Ids.D1);
        _operations.Kept = record => _runtime.Written(record.P, record);
        var refreshed = 0;
        _runtime.Recovered += () => refreshed++;
        _operations.LogRefuses = kind => kind == "alarm.acknowledged";

        var batch = (await _alarms.AcknowledgeManyAsync([alarm.Id, other.Id], _op, Ct)).Value;
        batch.Items.ShouldAllBe(i => i.Error!.Code.Value == PipelineErrors.OperationNotConfirmedCode);
        foreach (var id in new[] { alarm.Id, other.Id })
        {
            (Current(id).State, Current(id).AcknowledgedBy).ShouldBe((AlarmState.Active, null));
        }

        refreshed.ShouldBeGreaterThan(0, "the open lists are read again");

        // What is in the log stays: of two records in one action the first was kept.
        var emitter = Emitter(Ids.D1, 1);
        _runtime.Handle(emitter, [new AlarmRequest.Resolve(rule.Id, Ids.D1, _t0.AddSeconds(1), false)]);
        _runtime.Written(emitter.Partition, _partitions.Records[^1]);
        _operations.LogRefuses = kind => kind == "alarm.closed";
        (await _alarms.FinishAsync(alarm.Id, _op, null, Ct)).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotConfirmedCode);
        (Current(alarm.Id).State, Current(alarm.Id).AcknowledgedBy).ShouldBe((AlarmState.Resolved, _op.User));

        // Nothing stands in the way of the next person.
        _operations.LogRefuses = _ => false;
        (await _alarms.AcknowledgeAsync(other.Id, _op, Ct)).IsSuccess.ShouldBeTrue();
        Current(other.Id).State.ShouldBe(AlarmState.Acknowledged);
    }
}
