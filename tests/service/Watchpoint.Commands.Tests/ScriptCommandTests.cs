using System.Diagnostics.CodeAnalysis;
using Shouldly;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Pipeline.Contracts;
using Xunit;

namespace Watchpoint.Commands.Tests;

/// <summary>What commands have for scripts (spec CMD §5, §8): all or none, no proof from a script, waiting for the outcome.</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "U")]
[Trait("spec", "CMD")]
public sealed class ScriptCommandTests : IAsyncDisposable
{
    private readonly CommandsHarness _h = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _h.DisposeAsync();

    [Fact]
    public async Task CMD_U_166_All_or_none_refuses_the_whole_group_before_anything_is_recorded()
    {
        var doors = Doors(3);
        _h.AddDoor(doors[1], enabled: false);

        var refused = (await _h.Service.RequestAsync(Group(doors) with { AllOrNone = true }, Ct)).ShouldFailWith("commands.target.disabled");
        refused.Args["deviceId"].ShouldBe(doors[1].Value);
        _h.Log.ShouldBeEmpty();
        _h.Sys.Records.ShouldBeEmpty();

        _h.AddDoor(doors[1]);
        var accepted = await _h.AcceptAsync(Group(doors) with { AllOrNone = true });
        _h.Service.GetGroup(accepted.Id).ShouldBeSuccess().Children.ShouldAllBe(c => c.State == CommandState.Queued && c.Refusal == null);
    }

    [Fact]
    public async Task CMD_U_167_A_right_that_asks_for_a_proof_at_each_use_is_refused_to_a_script()
    {
        _h.Authorizer.Allowed[_h.Operator] = new CommandConstraints(StepUpRequired: true);

        (await _h.Service.RequestAsync(_h.Request(issuer: Script), Ct)).ShouldFailWith("commands.step_up.not_possible");
        (await _h.Service.RequestAsync(Group(Doors(2)) with { AllOrNone = true }, Ct)).ShouldFailWith("commands.step_up.not_possible");
        _h.Log.ShouldNotContain(r => r.Envelope.Kind == CommandRecordKinds.Requested);
    }

    [Fact]
    public async Task CMD_U_168_Who_waits_hears_of_a_command_and_of_every_child_of_a_group()
    {
        var outcomes = new CommandOutcomes(_h.Directory, _h.Groups, _h.Time);
        var id = (await _h.AcceptAsync(_h.Request(issuer: Script))).Id;
        var one = outcomes.UntilAsync(id, c => c.State == CommandState.Cancelled, Ct);
        one.IsCompleted.ShouldBeFalse();
        (await _h.Service.CancelAsync(id, Script, Ct)).IsSuccess.ShouldBeTrue();
        (await one).Id.ShouldBe(id);

        var group = (await _h.AcceptAsync(Group(Doors(2)))).Id;
        var all = outcomes.GroupUntilAsync(group, g => g.Children.All(c => c.State == CommandState.Cancelled), Ct);
        foreach (var child in _h.Service.GetGroup(group).ShouldBeSuccess().Children)
        {
            all.IsCompleted.ShouldBeFalse();
            (await _h.Service.CancelAsync(child.CommandId!.Value, Script, Ct)).IsSuccess.ShouldBeTrue();
        }

        (await all).Id.ShouldBe(group);

        using var ends = new CancellationTokenSource();
        var never = outcomes.UntilAsync(id, _ => false, ends.Token);
        await ends.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(never);
    }

    [Fact]
    public async Task CMD_U_169_A_right_taken_away_in_the_middle_of_a_group_names_the_child_and_why()
    {
        var doors = Doors(3);
        // From the moment the group is recorded, which is after the check of all.
        _h.Authorizer.Decide = (device, allowed) => device.Id == doors[2] && _h.Sys.Records.Count > 0 ? CommandAuthorization.Deny(CommonErrors.Forbidden(PermissionCode.FromTrusted("commands.openable.open"))) : allowed;

        var group = await _h.AcceptAsync(Group(doors) with { AllOrNone = true });

        var children = _h.Service.GetGroup(group.Id).ShouldBeSuccess().Children;
        children.Select(c => (c.Target, c.State, c.Refusal)).ShouldBe(
            [(doors[0], CommandState.Queued, null), (doors[1], CommandState.Queued, null), (doors[2], CommandState.Rejected, "common.forbidden")]);
    }

    [Fact]
    public async Task CMD_U_170_Every_record_of_a_command_says_which_script_and_run_caused_it()
    {
        var cause = new ScriptCause(TestIds.Of<ScriptId>(2), TestIds.Of<ScriptRunId>(7), 4);
        var id = (await _h.AcceptAsync(_h.Request(issuer: Script, correlation: new RecordCorrelation(Script: cause)))).Id;

        _h.RecordsOf(id).ShouldNotBeEmpty();
        _h.RecordsOf(id).ShouldAllBe(r => r.Envelope.Corr.Script == cause);
        var group = (await _h.AcceptAsync(Group(Doors(2)) with { Correlation = new RecordCorrelation(Script: cause) })).Id;
        foreach (var child in _h.Service.GetGroup(group).ShouldBeSuccess().Children)
        {
            _h.RecordsOf(child.CommandId!.Value).ShouldAllBe(r => r.Envelope.Corr.Script == cause);
        }
    }

    private CommandIssuer.Script Script => new(TestIds.Of<ScriptId>(2), _h.Operator, TestIds.Of<ScriptRunId>(7));

    private List<DeviceId> Doors(int count) => [.. Enumerable.Range(1, count).Select(n => _h.AddDoor(TestIds.Device(n)))];

    private CommandRequest Group(IReadOnlyList<DeviceId> doors) => _h.Request(issuer: Script) with { Target = new CommandTargetSpec.Devices(doors) };
}
