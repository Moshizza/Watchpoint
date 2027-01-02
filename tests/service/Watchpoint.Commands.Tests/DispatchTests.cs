using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal;
using Watchpoint.Commands.Internal.Dispatch;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Xunit;
using CommandPriority = Watchpoint.Commands.Contracts.CommandPriority;

namespace Watchpoint.Commands.Tests;

/// <summary>Dispatch to the connections: queues, per-device serialisation, limits, results and recovery (spec CMD §7–§8; T2.02).</summary>
[Trait("layer", "U")]
[Trait("spec", "CMD")]
public sealed class DispatchTests : IAsyncDisposable
{
    private readonly CommandsHarness _h = new(dispatch: true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _h.DisposeAsync();

    [Fact]
    public async Task CMD_U_031_Dispatcher_takes_the_highest_priority_first()
    {
        Use(o => o.MaxInFlightPerConnection = 1);
        var blocker = await QueueAsync(Door(10));
        await UntilCallsAsync(1);
        var background = await QueueAsync(Door(11), CommandPriority.Background);
        var normal = await QueueAsync(Door(12), CommandPriority.Normal);
        var high = await QueueAsync(Door(13));
        var critical = await QueueAsync(Door(14), CommandPriority.Critical, _h.Supervisor);

        await CompleteInTurnAsync(blocker, critical, high, normal, background);

        CalledIds().ShouldBe([blocker, critical, high, normal, background]);
    }

    [Fact]
    public async Task CMD_U_159_A_node_that_stops_notes_what_the_device_answered_and_leaves_the_others_in_the_queue()
    {
        var sent = await QueueAsync(_h.Door);
        await UntilCallsAsync(1);
        var waiting = await QueueAsync(_h.Door);

        _h.Dispatch!.BeginNothing();
        var stopped = _h.Dispatch.FinishAsync(Ct);
        _h.Connections.Set(_h.Connection, ConnectionState.Reconnecting); // the connection stops with the node
        stopped.IsCompleted.ShouldBeFalse("the device has not answered");
        _h.Channel.Complete(sent.Value, ConnectorCommandResult.Succeeded());
        await stopped.WaitAsync(TestTimeouts.Default, Ct);

        // At this moment, before the pipeline and the event log end.
        _h.RecordsOf(sent)[^1].Envelope.Kind.ShouldBe(CommandRecordKinds.Succeeded);
        _h.Command(waiting).State.ShouldBe(CommandState.Queued, "it did not begin: the next start sends it");
        CalledIds().ShouldBe([sent]);
    }

    [Fact]
    public async Task CMD_U_160_A_command_written_down_as_sent_when_the_node_stops_goes_back_into_the_queue()
    {
        var way = new TaskCompletionSource();
        var id = await RequestedOnTheWayAsync(way.Task);

        _h.Dispatch!.BeginNothing();
        var stopped = _h.Dispatch.FinishAsync(Ct);
        way.SetResult();
        await stopped.WaitAsync(TestTimeouts.Default, Ct);

        _h.Channel.Calls.ShouldBeEmpty();
        _h.RecordsOf(id).Select(r => r.Envelope.Kind).TakeLast(2).ShouldBe([CommandRecordKinds.Dispatched, CommandRecordKinds.Queued]);
        (_h.Command(id).State, _h.Command(id).Attempt).ShouldBe((CommandState.Queued, 2));
    }

    [Fact]
    public async Task CMD_U_161_A_stop_with_nothing_under_way_does_not_wait_and_one_that_hangs_ends_in_time()
    {
        _h.Channel.Handler = _ => ConnectorCommandResult.Succeeded();
        await UntilStateAsync(await QueueAsync(Door(2)), CommandState.Succeeded);
        await _h.Dispatch!.Of(_h.Connection)!.IdleAsync(Ct).WaitAsync(TestTimeouts.Default, Ct);

        (_h.Channel.Handler, _h.Channel.IgnoreCancellation) = (null, true);
        await QueueAsync(_h.Door);
        await UntilCallsAsync(2);
        _h.Dispatch.BeginNothing();
        var hangs = _h.Dispatch.FinishAsync(Ct);
        _h.Time.Advance(CommandDispatch.FinishWithin - TimeSpan.FromMilliseconds(1));
        hangs.IsCompleted.ShouldBeFalse();
        _h.Time.Advance(TimeSpan.FromMilliseconds(1));
        await Should.ThrowAsync<OperationCanceledException>(() => hangs.WaitAsync(TestTimeouts.Default, Ct)); // and with it the loops that waited

        using var over = new CancellationTokenSource();
        var cancelled = _h.Dispatch.FinishAsync(over.Token);
        await over.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => cancelled);
    }

    [Fact]
    public async Task CMD_U_165_A_device_gets_a_command_once_also_when_the_log_takes_its_result_late()
    {
        var id = await QueueAsync(_h.Door);
        await UntilCallsAsync(1);

        // The log does not take the result.
        _h.Partitions.LogRefuses = kind => kind == CommandRecordKinds.Succeeded;
        _h.Operations.LosesAnswer = _ => true;
        _h.Channel.Complete(id.Value, ConnectorCommandResult.Succeeded());
        var asked = _h.Operations.Steps;
        await Eventually.UntilAsync(
            () =>
            {
                _h.Time.Advance(TimeSpan.FromMilliseconds(100));
                return _h.Operations.Steps > asked + 2;
            },
            ct: Ct);
        _h.Command(id).State.ShouldBe(CommandState.Dispatched, "nobody is told that it failed");

        _h.Partitions.LogRefuses = null;
        _h.Operations.LosesAnswer = _ => false;
        await Eventually.UntilAsync(
            () =>
            {
                _h.Time.Advance(TimeSpan.FromMilliseconds(100));
                return _h.Command(id).State == CommandState.Succeeded;
            },
            ct: Ct);
        CalledIds().ShouldBe([id]);
        _h.RecordsOf(id).Count(r => r.Envelope.Kind == CommandRecordKinds.Succeeded).ShouldBe(1);
    }

    [Fact]
    public async Task CMD_U_171_A_command_whose_result_the_log_refuses_for_good_ends_as_unknown_without_a_restart()
    {
        var id = await QueueAsync(_h.Door);
        await UntilCallsAsync(1);
        _h.Partitions.LogRefuses = kind => kind is CommandRecordKinds.Succeeded or CommandRecordKinds.Failed;
        _h.Channel.Complete(id.Value, ConnectorCommandResult.Succeeded());
        await Eventually.UntilAsync(() => _h.Partitions.Refused == 1, ct: Ct);

        // Also the unknown end is refused: the command stays as the log has it, and the next try is a minute later.
        await _h.TickAsync();
        var refused = _h.Partitions.Refused;
        refused.ShouldBe(2);
        await _h.TickAsync();
        _h.Partitions.Refused.ShouldBe(refused);
        _h.Command(id).State.ShouldBe(CommandState.Dispatched);

        _h.Partitions.LogRefuses = kind => kind == CommandRecordKinds.Succeeded;
        _h.Time.Advance(PendingCommandStore.EndAgain);
        await _h.TickAsync();
        _h.Command(id).State.ShouldBe(CommandState.Failed);
        _h.Command(id).Failure!.MessageKey.ShouldBe("errors.commands.outcome_unknown");
        CalledIds().ShouldBe([id]);
        await _h.TickAsync();
        _h.RecordsOf(id).Count(r => r.Envelope.Kind == CommandRecordKinds.Failed).ShouldBe(1);
    }

    [Fact]
    public async Task CMD_U_129_A_command_whose_connector_stopped_under_it_has_an_unknown_outcome()
    {
        var id = await QueueAsync(_h.Door);
        await UntilCallsAsync(1);
        _h.Channel.Complete(id.Value, ConnectorCommandResult.Failed(FailureCategory.ConnectionDown, ConnectorMessage.Of(CommandNotDone.Interrupted)));
        await UntilStateAsync(id, CommandState.Failed);
        var failure = _h.Command(id).Failure!;
        (failure.Category, failure.MessageKey).ShouldBe((FailureCategory.Conflict, "errors.commands.outcome_unknown"));
    }

    [Fact]
    public async Task CMD_U_156_A_command_whose_device_the_connection_does_not_have_was_not_sent_and_says_so()
    {
        var id = await QueueAsync(_h.Door);
        await UntilCallsAsync(1);
        _h.Channel.Complete(id.Value, ConnectorCommandResult.Failed(FailureCategory.InvalidState, ConnectorMessage.Of(CommandNotDone.NotImported)));
        await UntilStateAsync(id, CommandState.Failed);
        var failure = _h.Command(id).Failure!;
        (failure.Category, failure.MessageKey).ShouldBe((FailureCategory.InvalidState, "errors.commands.target.not_ready"));
        _h.Logs.WithEventId(2410).ShouldHaveSingleItem().RenderedMessage.ShouldContain("errors.commands.target.not_ready");
    }

    [Fact]
    public async Task CMD_U_032_Second_command_on_the_same_device_waits_other_devices_proceed()
    {
        var first = await QueueAsync(_h.Door);
        var second = await QueueAsync(_h.Door);
        var other = await QueueAsync(Door(2));

        await UntilCallsAsync(2);
        CalledIds().ShouldBe([first, other], ignoreOrder: true);
        _h.Command(second).State.ShouldBe(CommandState.Queued);

        _h.Channel.Complete(first.Value, ConnectorCommandResult.Succeeded());
        await UntilCallsAsync(3);
        CalledIds()[2].ShouldBe(second);
    }

    [Fact]
    public async Task CMD_U_033_At_most_MaxInFlightPerConnection_commands_in_flight()
    {
        Use(o => o.MaxInFlightPerConnection = 2);
        var ids = new List<CommandId>();
        for (var i = 0; i < 4; i++)
        {
            ids.Add(await QueueAsync(Door(20 + i)));
        }

        await UntilCallsAsync(2);
        _h.Channel.Waiting.ShouldBe(2);
        _h.Dispatch!.Of(_h.Connection)!.InFlight.ShouldBe(2);

        _h.Channel.Complete(CalledIds()[0].Value, ConnectorCommandResult.Succeeded());
        await UntilCallsAsync(3);
        _h.Channel.ReleaseAll();
        await UntilCallsAsync(4);
        _h.Channel.ReleaseAll();
        _h.Channel.MaxInFlight.ShouldBe(2);
    }

    [Fact]
    public async Task CMD_U_034_Fail_fast_when_disconnected_by_default()
    {
        _h.Connections.Set(_h.Connection, ConnectionState.Reconnecting);

        var id = await QueueAsync(_h.Door);

        var failed = await UntilStateAsync(id, CommandState.Failed);
        failed.Failure!.Category.ShouldBe(FailureCategory.ConnectionDown);
        failed.Failure.MessageKey.ShouldBe("errors.commands.connection.down");
        failed.Failure.Args["state"].ShouldBe("Reconnecting");
        _h.Channel.Calls.ShouldBeEmpty();
        _h.RecordsOf(id).Select(r => r.Envelope.Kind).ShouldBe([CommandRecordKinds.Requested, CommandRecordKinds.Queued, CommandRecordKinds.Failed]);
    }

    [Fact]
    public async Task CMD_U_035_Kept_queued_when_fail_fast_is_disabled_then_expires()
    {
        Use(o => o.FailFastWhenDisconnected = false);
        _h.Connections.Set(_h.Connection, ConnectionState.Faulted);
        var id = await QueueAsync(_h.Door);
        var expiresAt = _h.Command(id).ExpiresAt;

        _h.Time.Advance(expiresAt - _h.Time.GetUtcNow() - TimeSpan.FromSeconds(1));
        Nudge();
        await Task.Yield();
        _h.Command(id).State.ShouldBe(CommandState.Queued);

        _h.Time.Advance(TimeSpan.FromSeconds(1));
        Nudge();
        await UntilStateAsync(id, CommandState.Expired);
        _h.Channel.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task CMD_U_095_Fail_fast_during_an_upgrade_says_so_even_while_starting()
    {
        _h.Connections.UpgradingNow.Add(_h.Connection);
        _h.Connections.Set(_h.Connection, ConnectionState.Starting);

        var id = await QueueAsync(_h.Door);

        var failed = await UntilStateAsync(id, CommandState.Failed);
        failed.Failure!.Category.ShouldBe(FailureCategory.ConnectionDown);
        failed.Failure.MessageKey.ShouldBe("errors.commands.connection.upgrading");
        _h.Channel.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task CMD_U_036_NotBefore_is_respected()
    {
        var notBefore = _h.Time.GetUtcNow().AddSeconds(30);
        var id = (await _h.AcceptAsync(_h.Request(notBefore: notBefore))).Id;
        var now = await QueueAsync(Door(2));

        await UntilCallsAsync(1);
        CalledIds().ShouldBe([now]);

        _h.Time.Advance(TimeSpan.FromSeconds(30));
        Nudge();
        await UntilCallsAsync(2);
        CalledIds()[1].ShouldBe(id);
    }

    [Fact]
    public async Task CMD_U_086_A_queued_command_is_not_sent_when_its_requester_lost_the_right()
    {
        var notBefore = _h.Time.GetUtcNow().AddSeconds(30);
        var id = (await _h.AcceptAsync(_h.Request(notBefore: notBefore))).Id;
        _h.Authorizer.Allowed.Remove(_h.Operator);

        _h.Time.Advance(TimeSpan.FromSeconds(30));
        Nudge();

        var command = await UntilStateAsync(id, CommandState.Rejected);
        command.Failure!.MessageKey.ShouldBe("errors.commands.requester_right_lost");
        command.CompletedAt.ShouldNotBeNull();
        _h.Channel.Calls.ShouldBeEmpty();
        await Eventually.UntilAsync(() => _h.Audit.Records.Count == 2, TimeSpan.FromSeconds(5), "the refusal is in the audit", ct: Ct);
        var audited = _h.Audit.Records.Last();
        audited.Action.Value.ShouldBe("commands.rejected");
        audited.Outcome.ShouldBe(AuditOutcome.Denied);
        audited.CorrelationId.ShouldBe(id.Value);

        // The device is free again.
        _h.Authorizer.Allowed[_h.Operator] = CommandConstraints.None;
        var next = await QueueAsync(_h.Door);
        await UntilCallsAsync(1);
        CalledIds().ShouldBe([next]);
    }

    [Fact]
    public async Task CMD_U_087_An_approved_command_is_not_sent_when_its_approver_lost_the_right()
    {
        _h.Authorizer.Allowed[_h.Operator] = new CommandConstraints(ApprovalRequired: true);
        var notBefore = _h.Time.GetUtcNow().AddSeconds(30);
        var (kept, lost) = ((await _h.AcceptAsync(_h.Request(target: Door(2), notBefore: notBefore))).Id, (await _h.AcceptAsync(_h.Request(notBefore: notBefore))).Id);
        var colleague = UserId.New();
        _h.Authorizer.Approvers.Add(colleague);
        (await _h.Service.ApproveAsync(kept, _h.Supervisor, _h.Session, Ct)).ShouldBeSuccess();
        (await _h.Service.ApproveAsync(lost, colleague, _h.Session, Ct)).ShouldBeSuccess();
        _h.Authorizer.Approvers.Remove(colleague);

        _h.Time.Advance(TimeSpan.FromSeconds(30));
        Nudge();

        (await UntilStateAsync(lost, CommandState.Rejected)).Failure!.MessageKey.ShouldBe("errors.commands.approver_right_lost");
        await UntilCallsAsync(1);
        CalledIds().ShouldBe([kept]);
    }

    [Fact]
    public async Task CMD_U_088_The_right_is_looked_up_for_the_time_of_the_request()
    {
        var requested = _h.Time.GetUtcNow();
        await _h.AcceptAsync(_h.Request(notBefore: requested.AddSeconds(30)));

        _h.Time.Advance(TimeSpan.FromSeconds(30));
        Nudge();
        await UntilCallsAsync(1);

        _h.Authorizer.Calls.ShouldBe(2);
        _h.Authorizer.DecidedFor.ShouldBe(requested, TimeSpan.FromSeconds(1)); // so a schedule that ended meanwhile does not stop it
    }

    [Fact]
    public async Task CMD_U_090_While_the_rights_are_unread_the_commands_of_people_wait_and_those_of_the_service_go_on()
    {
        var automation = UserId.New();
        _h.Authorizer.Allowed[automation] = CommandConstraints.None;
        _h.Authorizer.MayMissChanges = true;
        var person = await QueueAsync(_h.Door);
        var tooLate = (await _h.AcceptAsync(_h.Request(target: Door(3)))).Id;
        var own = (await _h.AcceptAsync(_h.Request(target: Door(2), issuer: new CommandIssuer.Automation(AutomationId.New(), AutomationRunId.New(), automation)))).Id;

        await UntilCallsAsync(1);
        CalledIds().ShouldBe([own]);
        _h.Time.Advance(TimeSpan.FromSeconds(2));
        _h.Command(person).State.ShouldBe(CommandState.Queued);

        // Read again: it is looked at without anything signalling, and refused if the right is gone.
        _h.Authorizer.MayMissChanges = false;
        await Eventually.UntilAsync(() => Advance(TimeSpan.FromSeconds(2), () => CalledIds().Contains(person) && CalledIds().Contains(tooLate)), TimeSpan.FromSeconds(10), "the waiting commands are sent", ct: Ct);
    }

    [Fact]
    public async Task CMD_U_091_A_command_whose_time_is_over_expires_also_while_the_rights_are_unread()
    {
        _h.Authorizer.MayMissChanges = true;
        var id = await QueueAsync(_h.Door);

        _h.Time.Advance(_h.Command(id).ExpiresAt - _h.Time.GetUtcNow());

        await UntilStateAsync(id, CommandState.Expired);
        _h.Channel.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task CMD_U_037_Dispatched_record_is_durable_before_the_connector_call()
    {
        var seen = new List<bool>();
        _h.Channel.Handler = call =>
        {
            lock (seen)
            {
                seen.Add(_h.Log.Any(r => r.Envelope.Kind == CommandRecordKinds.Dispatched && r.Envelope.Corr.Command?.Value == call.CommandId));
            }

            return ConnectorCommandResult.Succeeded();
        };

        var id = await QueueAsync(_h.Door);

        await UntilStateAsync(id, CommandState.Succeeded);
        seen.ShouldBe([true]);
        var dispatched = _h.RecordsOf(id).Single(r => r.Envelope.Kind == CommandRecordKinds.Dispatched).BodyAs<CommandDispatchedBody>(CommandsHarness.Records);
        dispatched.Attempt.ShouldBe(1);
        var call = _h.Channel.Calls.Single();
        call.Command.ShouldBe("openable.open");
        call.Target.Key.ShouldBe(new DeviceKey("srv-1", "door-" + _h.Door.Value));
        call.Deadline.ShouldBe(_h.Command(id).DispatchedAt!.Value + TimeSpan.FromSeconds(10));
        call.Priority.ShouldBe(Integration.Abstractions.Model.CommandPriority.High);
    }

    [Fact]
    public async Task CMD_U_038_Result_mapping_succeeded_failed_with_category_and_message_not_supported()
    {
        var succeeded = await QueueAsync(_h.Door);
        var failed = await QueueAsync(Door(2));
        var unsupported = await QueueAsync(Door(3));
        await UntilCallsAsync(3);

        _h.Channel.Complete(succeeded.Value, ConnectorCommandResult.Succeeded());
        _h.Channel.Complete(failed.Value, ConnectorCommandResult.Failed(FailureCategory.RefusedBySystem, ConnectorMessage.Of("doorBlocked", ("door", 7)), "E42"));
        _h.Channel.Complete(unsupported.Value, ConnectorCommandResult.NotSupported());

        await UntilStateAsync(succeeded, CommandState.Succeeded);
        var refusal = (await UntilStateAsync(failed, CommandState.Failed)).Failure!;
        refusal.Category.ShouldBe(FailureCategory.RefusedBySystem);
        refusal.MessageKey.ShouldBe("packages.sim.doorBlocked");
        refusal.Args["door"].ShouldBe("7");
        refusal.VendorCode.ShouldBe("E42");
        var notSupported = (await UntilStateAsync(unsupported, CommandState.Failed)).Failure!;
        notSupported.Category.ShouldBe(FailureCategory.NotSupported);
        notSupported.MessageKey.ShouldBe("errors.commands.not_supported");
        _h.RecordsOf(succeeded).Single(r => r.Envelope.Kind == CommandRecordKinds.Succeeded)
            .BodyAs<CommandSucceededBody>(CommandsHarness.Records).DurationMs.ShouldBeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public async Task CMD_U_039_Deadline_gives_TimedOut_and_a_late_connector_success_is_ignored()
    {
        _h.Channel.IgnoreCancellation = true;
        var id = await QueueAsync(_h.Door);
        await UntilCallsAsync(1);

        _h.Time.Advance(TimeSpan.FromSeconds(10));
        await UntilStateAsync(id, CommandState.TimedOut);
        _h.Channel.Complete(id.Value, ConnectorCommandResult.Succeeded());

        var other = await QueueAsync(_h.Door);
        await UntilCallsAsync(2);
        _h.Channel.ReleaseAll();
        await UntilStateAsync(other, CommandState.Succeeded);
        _h.Command(id).State.ShouldBe(CommandState.TimedOut);
        _h.RecordsOf(id).Select(r => r.Envelope.Kind).ShouldNotContain(CommandRecordKinds.Succeeded);
    }

    [Fact]
    public async Task CMD_U_040_Connector_exception_gives_Failed_InternalError()
    {
        _h.Channel.Handler = _ => throw new InvalidOperationException("connector bug");

        var id = await QueueAsync(_h.Door);

        var failure = (await UntilStateAsync(id, CommandState.Failed)).Failure!;
        failure.Category.ShouldBe(FailureCategory.InternalError);
        failure.MessageKey.ShouldBe("errors.commands.connector.failed");
        _h.Logs.WithEventId(2413).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task CMD_U_041_Recovery_requeues_Queued_commands_in_priority_order()
    {
        Use(o => o.MaxInFlightPerConnection = 1);
        _h.Processor.Sink = null; // the node stopped before dispatching them
        var background = await QueueAsync(_h.Door, CommandPriority.Background);
        _h.Time.Advance(TimeSpan.FromSeconds(1));
        var normalFirst = await QueueAsync(_h.Door, CommandPriority.Normal);
        _h.Time.Advance(TimeSpan.FromSeconds(1));
        var normalSecond = await QueueAsync(_h.Door, CommandPriority.Normal);
        var critical = await QueueAsync(_h.Door, CommandPriority.Critical, _h.Supervisor);
        _h.Processor.Sink = _h.Dispatch;

        _h.Dispatch!.Recovered(Partitioning.Of(_h.Door));

        await CompleteInTurnAsync(critical, normalFirst, normalSecond, background);
        CalledIds().ShouldBe([critical, normalFirst, normalSecond, background]);
    }

    [Fact]
    public async Task CMD_U_042_Recovery_requeues_a_dispatched_idempotent_first_attempt_as_attempt_2()
    {
        var id = await DispatchedBeforeCrashAsync(attempt: 1);

        _h.Dispatch!.Recovered(Partitioning.Of(_h.Door));

        await UntilCallsAsync(1);
        _h.Channel.Calls[0].Attempt.ShouldBe(2);
        var requeued = _h.RecordsOf(id).Where(r => r.Envelope.Kind == CommandRecordKinds.Queued).Last().BodyAs<CommandQueuedBody>(CommandsHarness.Records);
        requeued.Attempt.ShouldBe(2);
        _h.Channel.ReleaseAll();
        (await UntilStateAsync(id, CommandState.Succeeded)).Attempt.ShouldBe(2);
    }

    [Fact]
    public async Task CMD_U_043_Recovery_fails_a_dispatched_non_idempotent_or_second_attempt_with_outcome_unknown()
    {
        var second = await DispatchedBeforeCrashAsync(attempt: 2);
        var door = Door(2);
        var type = CommandsHarness.DoorType;
        var open = type.Commands[CommandsHarness.Open] with { Idempotent = false };
        var nonIdempotent = type with
        {
            Ref = new TypeRef(TypeId.FromTrusted("ac.door.once"), new SemVersion(1, 0, 0)),
            Commands = new Dictionary<CommandPath, CommandDefinition>(type.Commands) { [CommandsHarness.Open] = open },
        };
        _h.Types.Types[nonIdempotent.Ref] = nonIdempotent;
        _h.Registry.Devices[door] = _h.Registry.Devices[door] with { Type = nonIdempotent.Ref };
        var once = await DispatchedBeforeCrashAsync(attempt: 1, door);

        _h.Dispatch!.Recovered(Partitioning.Of(_h.Door));
        _h.Dispatch.Recovered(Partitioning.Of(door));

        foreach (var id in new[] { second, once })
        {
            var failure = (await UntilStateAsync(id, CommandState.Failed)).Failure!;
            failure.Category.ShouldBe(FailureCategory.Conflict);
            failure.MessageKey.ShouldBe("errors.commands.outcome_unknown");
        }

        _h.Channel.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task CMD_U_044_Recovery_keeps_AwaitingApproval_and_its_expiry_still_applies()
    {
        _h.Authorizer.Allowed[_h.Operator] = new CommandConstraints(ApprovalRequired: true);
        _h.Processor.Sink = null;
        var id = (await _h.AcceptAsync(_h.Request())).Id;
        _h.Processor.Sink = _h.Dispatch;

        _h.Dispatch!.Recovered(Partitioning.Of(_h.Door));
        await _h.TickAsync();

        _h.Command(id).State.ShouldBe(CommandState.AwaitingApproval);
        _h.Time.Advance(_h.Options.ApprovalWindow);
        await _h.TickAsync();
        (await UntilStateAsync(id, CommandState.Rejected)).Failure!.MessageKey.ShouldBe("errors.commands.approval.expired");
        _h.Channel.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task CMD_U_125_Recovery_goes_on_with_a_command_whose_first_state_was_not_written()
    {
        _h.Processor.Sink = null; // the two requests below are only the models of the others
        var accepted = _h.Command((await _h.AcceptAsync(_h.Request())).Id);
        _h.Authorizer.Allowed[_h.Operator] = new CommandConstraints(ApprovalRequired: true);
        var waiting = _h.Command((await _h.AcceptAsync(_h.Request())).Id);
        (await _h.Service.CancelAsync(accepted.Id, _h.User(), TestContext.Current.CancellationToken)).ShouldBeSuccess();
        _h.Processor.Sink = _h.Dispatch;

        // The node died between the two records of a request.
        var queued = await RequestedOnlyAsync(accepted.Id);
        var approval = await RequestedOnlyAsync(waiting.Id);
        _h.Command(queued).State.ShouldBe(CommandState.Requested);

        _h.Dispatch!.Recovered(Partitioning.Of(_h.Door));

        await UntilStateAsync(queued, CommandState.Dispatched);
        _h.Channel.ReleaseAll();
        await UntilStateAsync(queued, CommandState.Succeeded);
        (await UntilStateAsync(approval, CommandState.AwaitingApproval)).Approval!.RequestExpiresAt.ShouldBe(waiting.Approval!.RequestExpiresAt);
        CalledIds().ShouldBe([queued]);
    }

    [Fact]
    public async Task CMD_U_045_Queue_lanes_are_FIFO_within_a_priority()
    {
        Use(o => o.MaxInFlightPerConnection = 1);
        var blocker = await QueueAsync(Door(30));
        await UntilCallsAsync(1);
        var first = await QueueAsync(Door(31), CommandPriority.Normal);
        var second = await QueueAsync(Door(32), CommandPriority.Normal);
        var third = await QueueAsync(Door(33), CommandPriority.Normal);

        await CompleteInTurnAsync(blocker, first, second, third);

        CalledIds().ShouldBe([blocker, first, second, third]);
    }

    [Fact]
    public async Task CMD_U_046_Commands_of_a_locked_device_are_skipped_without_blocking_the_lane()
    {
        var running = await QueueAsync(_h.Door);
        await UntilCallsAsync(1);
        var waiting = await QueueAsync(_h.Door, CommandPriority.Critical, _h.Supervisor);
        var lower = await QueueAsync(Door(2), CommandPriority.Background);

        await UntilCallsAsync(2);
        CalledIds()[1].ShouldBe(lower);
        _h.Command(waiting).State.ShouldBe(CommandState.Queued);

        _h.Channel.Complete(running.Value, ConnectorCommandResult.Succeeded());
        await UntilCallsAsync(3);
        CalledIds()[2].ShouldBe(waiting);
    }

    [Fact]
    public async Task CMD_U_047_Dispatcher_survives_a_connection_restart_queued_commands_wait()
    {
        // Fail fast stays on: a connection that is starting is not down (CMD §7 step 3), its commands wait.
        var before = await QueueAsync(_h.Door);
        await UntilCallsAsync(1);
        _h.Channel.Complete(before.Value, ConnectorCommandResult.Succeeded());
        await UntilStateAsync(before, CommandState.Succeeded);

        _h.Connections.Set(_h.Connection, ConnectionState.Stopping);
        _h.Connections.Set(_h.Connection, ConnectionState.Starting);
        var during = await QueueAsync(_h.Door);
        await Task.Yield();
        _h.Command(during).State.ShouldBe(CommandState.Queued);
        _h.Channel.Calls.Count.ShouldBe(1);

        _h.Connections.Set(_h.Connection, ConnectionState.Connected);
        await UntilCallsAsync(2);
        CalledIds()[1].ShouldBe(during);
    }

    [Fact]
    public async Task CMD_U_048_Metrics_recorded_per_outcome_and_queue_gauge()
    {
        _h.Channel.Handler = call => call.Target.Key.NativeId.EndsWith(Door(2).Value.ToString(), StringComparison.Ordinal)
            ? ConnectorCommandResult.Failed(FailureCategory.DeviceOffline, ConnectorMessage.Of("offline"))
            : ConnectorCommandResult.Succeeded();
        var ok = await QueueAsync(Door(3), path: CommandsHarness.Reset);
        var ko = await QueueAsync(Door(2), path: CommandsHarness.Reset);
        await UntilStateAsync(ok, CommandState.Succeeded);
        await UntilStateAsync(ko, CommandState.Failed);

        _h.Meters.Values("watchpoint.commands.latency", ("path", "maintenance.reset"), ("state", "Succeeded")).Count.ShouldBe(1);
        _h.Meters.Values("watchpoint.commands.latency", ("path", "maintenance.reset"), ("state", "Failed")).Count.ShouldBe(1);

        Use(o => o.FailFastWhenDisconnected = false);
        _h.Connections.Set(_h.Connection, ConnectionState.Reconnecting);
        await QueueAsync(_h.Door);
        await QueueAsync(Door(4), CommandPriority.Background);
        await Eventually.UntilAsync(() => _h.Dispatch!.Of(_h.Connection)!.Queued(CommandPriority.Background) == 1, ct: TestContext.Current.CancellationToken);
        _h.Meters.Observe();
        var connection = _h.Connection.Value;
        _h.Meters.Values("watchpoint.commands.queue", ("connection", connection.ToString()), ("priority", "High")).ShouldBe([1]);
        _h.Meters.Values("watchpoint.commands.queue", ("connection", connection.ToString()), ("priority", "Background")).ShouldBe([1]);
        _h.Meters.Values("watchpoint.commands.queue", ("connection", connection.ToString()), ("priority", "Critical")).ShouldBe([0]);
    }

    [Fact]
    public async Task CMD_U_049_Command_for_a_device_deleted_while_queued_fails_with_target_missing()
    {
        Use(o => o.FailFastWhenDisconnected = false);
        _h.Connections.Set(_h.Connection, ConnectionState.Reconnecting);
        var id = await QueueAsync(_h.Door);
        await Eventually.UntilAsync(() => _h.Dispatch!.Of(_h.Connection)?.Queued(CommandPriority.High) == 1, ct: TestContext.Current.CancellationToken);

        _h.Registry.Devices.TryRemove(_h.Door, out _).ShouldBeTrue();
        _h.Connections.Set(_h.Connection, ConnectionState.Connected);

        var failure = (await UntilStateAsync(id, CommandState.Failed)).Failure!;
        failure.Category.ShouldBe(FailureCategory.InvalidState);
        failure.MessageKey.ShouldBe("errors.commands.target.not_found");
        _h.Channel.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task CMD_U_050_Background_progresses_when_no_higher_priority_work_is_waiting()
    {
        Use(o => o.MaxInFlightPerConnection = 1);
        var blocker = await QueueAsync(Door(40));
        await UntilCallsAsync(1);
        var background = await QueueAsync(Door(41), CommandPriority.Background);
        var high = await QueueAsync(Door(42));

        await CompleteInTurnAsync(blocker, high, background);
        var later = await QueueAsync(Door(43));
        await CompleteInTurnAsync(later);

        CalledIds().ShouldBe([blocker, high, background, later]);
        _h.Command(background).State.ShouldBe(CommandState.Succeeded);
    }

    /// <summary>Changes settings; the dispatchers read them live.</summary>
    private void Use(Action<CommandsOptions> configure) => configure(_h.Options);

    private DeviceId Door(int n) =>
        _h.Registry.Devices.ContainsKey(TestIds.Device(n)) ? TestIds.Device(n) : _h.AddDoor(TestIds.Device(n));

    private async Task<CommandId> QueueAsync(DeviceId door, CommandPriority? priority = null, UserId? user = null, CommandPath? path = null)
    {
        var accepted = await _h.AcceptAsync(_h.Request(path: path, target: door, priority: priority, issuer: _h.User(user)));
        return accepted.Id;
    }

    /// <summary>A request like <paramref name="model"/> of which only the first record is in the log.</summary>
    private async Task<CommandId> RequestedOnlyAsync(CommandId model)
    {
        var record = _h.RecordsOf(model).First(r => r.Envelope.Kind == CommandRecordKinds.Requested);
        var command = record.BodyAs<Command>(CommandsHarness.Records) with { Id = CommandId.From(Guid.CreateVersion7()), ClientCommandId = null };
        await _h.Partitions.DeliverAsync(record.Envelope.P, _h.Codec.Envelope(CommandRecordKinds.Requested, command, command, _h.Time.GetUtcNow()));
        return command.Id;
    }

    /// <summary>A command recorded as dispatched (attempt <paramref name="attempt"/>) by a node that then stopped.</summary>
    private async Task<CommandId> DispatchedBeforeCrashAsync(int attempt, DeviceId? door = null)
    {
        _h.Processor.Sink = null;
        var id = await QueueAsync(door ?? _h.Door);
        if (attempt > 1)
        {
            await _h.DeliverAsync(id, CommandRecordKinds.Dispatched, new CommandDispatchedBody(id, 1, null));
            await _h.DeliverAsync(id, CommandRecordKinds.Queued, new CommandQueuedBody(id, CommandPriority.High, attempt));
        }

        await _h.DeliverAsync(id, CommandRecordKinds.Dispatched, new CommandDispatchedBody(id, attempt, null));
        _h.Processor.Sink = _h.Dispatch;
        _h.Command(id).State.ShouldBe(CommandState.Dispatched);
        return id;
    }

    /// <summary>Waits for each command's call in turn and completes it with success.</summary>
    private async Task CompleteInTurnAsync(params CommandId[] ids)
    {
        var start = _h.Channel.Calls.Count(c => !ids.Any(i => i.Value == c.CommandId));
        for (var i = 0; i < ids.Length; i++)
        {
            await UntilCallsAsync(start + i + 1);
            var called = _h.Channel.Calls[start + i].CommandId;
            _h.Channel.Complete(called, ConnectorCommandResult.Succeeded());
        }
    }

    private List<CommandId> CalledIds() => [.. _h.Channel.Calls.Select(c => CommandId.From(c.CommandId))];

    private Task UntilCallsAsync(int count) =>
        Eventually.UntilAsync(() => _h.Channel.Calls.Count >= count, because: $"{count} connector calls expected, saw {_h.Channel.Calls.Count}", ct: TestContext.Current.CancellationToken);

    private async Task<Command> UntilStateAsync(CommandId id, CommandState state)
    {
        await Eventually.UntilAsync(() => _h.Command(id).State == state, because: $"{id} should reach {state}, is {_h.Command(id).State}", ct: TestContext.Current.CancellationToken);
        return _h.Command(id);
    }

    private bool Advance(TimeSpan by, Func<bool> then)
    {
        _h.Time.Advance(by);
        return then();
    }

    /// <summary>A command whose partition is asked whether it may be sent, and answers when <paramref name="way"/> ends.</summary>
    private async Task<CommandId> RequestedOnTheWayAsync(Task way)
    {
        // The connection comes up after the request, so that only the question of the dispatch is held up.
        _h.Connections.Set(_h.Connection, ConnectionState.Starting);
        var id = await QueueAsync(_h.Door);
        var asked = new TaskCompletionSource();
        _h.Operations.OnTheWay = _ =>
        {
            asked.TrySetResult();
            return way;
        };
        _h.Connections.Set(_h.Connection, ConnectionState.Connected);
        await asked.Task.WaitAsync(TestTimeouts.Default, Ct);
        return id;
    }

    private void Nudge() => _h.Dispatch!.Of(_h.Connection)?.Signal();
}
