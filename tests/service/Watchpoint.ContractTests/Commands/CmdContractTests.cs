using Shouldly;
using Watchpoint.Commands.Contracts;
using Watchpoint.ContractTests.Integrations;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Commands;

/// <summary>CMD ↔ IRT, STA and PIP: commands requested through the API, dispatched to the simulator (integration matrix §3).</summary>
[Trait("layer", "C")]
[Trait("spec", "CMD")]
public sealed class CmdContractTests(PostgresContainerFixture postgres)
{
    private const string Unlock = "lockable.unlock";
    private static readonly PropertyPath _lockState = PropertyPath.FromTrusted("lockable.lockState");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task X_CMD_IRT_C_001_Every_simulator_failure_mode_maps_to_its_command_result_category()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_CMD_IRT_C_001_Every_simulator_failure_mode_maps_to_its_command_result_category), Ct);
        using var admin = await node.AdminAsync(Ct);

        // One embedded simulator per failure mode of lockable.unlock (C-SIM §6), and one without any.
        string?[] modes = [null, "refuse", "noEffect", "timeout", "error"];
        var doors = new Dictionary<string, DeviceId>();
        foreach (var mode in modes)
        {
            var connection = await Simulators.ConnectAsync(node, Embedded(mode));
            doors[mode ?? "none"] = Simulators.DoorId(node, connection);
        }

        var commands = new Dictionary<string, CommandId>();
        foreach (var (mode, door) in doors)
        {
            commands[mode] = await CommandSteps.RequestAsync(admin, door, Unlock, timeout: mode == "timeout" ? TimeSpan.FromSeconds(3) : null);
        }

        var results = new Dictionary<string, Command>();
        foreach (var (mode, id) in commands)
        {
            results[mode] = await CommandSteps.UntilAsync(node, id, CommandSteps.IsFinal, $"the {mode} command finished");
        }

        // Succeeded and its effect verified.
        results["none"].State.ShouldBe(CommandState.Verified);

        // A refusal: failed, refused by the system, with the package's message key (relative keys are qualified by IRT).
        results["refuse"].State.ShouldBe(CommandState.Failed);
        results["refuse"].Failure!.Category.ShouldBe(FailureCategory.RefusedBySystem);
        results["refuse"].Failure!.MessageKey.ShouldBe("packages.watchpoint.integration.simulator.errors.refused");

        // Answered "succeeded" without doing anything: CMD's own verification finds the effect missing.
        results["noEffect"].State.ShouldBe(CommandState.Unverified);
        results["noEffect"].CompletedAt.ShouldNotBeNull("it succeeded first");

        // Never answered: timed out at the deadline (the state is the result; `command.timedOut` carries no failure, CMD §6).
        results["timeout"].State.ShouldBe(CommandState.TimedOut);
        (results["timeout"].CompletedAt!.Value - results["timeout"].DispatchedAt!.Value).ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(3) - TimeSpan.FromMilliseconds(5));

        // The connector threw: an internal error, not the system's refusal.
        results["error"].State.ShouldBe(CommandState.Failed);
        results["error"].Failure!.Category.ShouldBe(FailureCategory.InternalError);
    }

    [Fact]
    public async Task X_CMD_STA_C_001_Verification_reads_real_STA_values_verified_on_the_effect_unverified_at_the_deadline()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_CMD_STA_C_001_Verification_reads_real_STA_values_verified_on_the_effect_unverified_at_the_deadline), Ct);
        using var admin = await node.AdminAsync(Ct);
        var states = node.Get<IStateReader>();
        var types = node.Get<ILogRecordTypeRegistry>();
        var working = Simulators.DoorId(node, await Simulators.ConnectAsync(node, Embedded(null)));
        var noEffect = Simulators.DoorId(node, await Simulators.ConnectAsync(node, Embedded("noEffect")));
        await UntilAsync(() => LockState(states, working) == "locked" && LockState(states, noEffect) == "locked", "both doors locked in STA");

        // The simulator unlocks the door and reports it: STA holds the new value, and the verification observed it there.
        var verified = await CommandSteps.UntilAsync(node, await CommandSteps.RequestAsync(admin, working, Unlock), CommandSteps.IsFinal, "the unlock finished");
        verified.State.ShouldBe(CommandState.Verified);
        LockState(states, working).ShouldBe("unlocked");
        var verification = (await node.ReadLogAsync(Ct)).Single(r => r.Envelope.Corr.Command == verified.Id && r.Envelope.Kind == CommandRecordKinds.Verified);
        verification.BodyAs<CommandVerificationBody>(types).Observed.ShouldBe(WpValue.Enum("unlocked"));

        // The simulator says it succeeded and changes nothing: STA keeps "locked", unverified once the effect's window passed.
        var unverified = await CommandSteps.UntilAsync(node, await CommandSteps.RequestAsync(admin, noEffect, Unlock), CommandSteps.IsFinal, "the unlock finished");
        unverified.State.ShouldBe(CommandState.Unverified);
        (unverified.VerifiedAt!.Value - unverified.CompletedAt!.Value).ShouldBeGreaterThanOrEqualTo((unverified.Verification!.Within ?? TimeSpan.Zero) - TimeSpan.FromMilliseconds(5),
            "unverified at the deadline, not before");
        LockState(states, noEffect).ShouldBe("locked");
    }

    [Fact]
    public async Task X_CMD_PIP_C_001_Command_records_are_ordered_with_the_device_observations_in_its_partition()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_CMD_PIP_C_001_Command_records_are_ordered_with_the_device_observations_in_its_partition), Ct);
        using var admin = await node.AdminAsync(Ct);
        var types = node.Get<ILogRecordTypeRegistry>();
        var door = Simulators.DoorId(node, await Simulators.ConnectAsync(node, Embedded(null)));
        await UntilAsync(() => LockState(node.Get<IStateReader>(), door) == "locked", "the door locked in STA");

        var id = await CommandSteps.RequestAsync(admin, door, Unlock);
        (await CommandSteps.UntilAsync(node, id, CommandSteps.IsFinal, "the unlock finished")).State.ShouldBe(CommandState.Verified);

        // Every record of the command is in the door's partition, next to the door's own observations.
        var partition = Partitioning.Of(door);
        var log = (await node.ReadLogAsync(Ct)).Where(r => r.Envelope.P == partition).OrderBy(r => r.Sequence).ToList();
        var mine = (await node.ReadLogAsync(Ct)).Where(r => r.Envelope.Corr.Command == id).ToList();
        mine.ShouldAllBe(r => r.Envelope.P == partition && r.Envelope.Dev == door);

        int At(string kind) => log.FindIndex(r => r.Envelope.Corr.Command == id && r.Envelope.Kind == kind);
        var unlocked = log.FindIndex(r => r.Envelope.Kind == RecordKinds.Property && r.Envelope.Dev == door
            && r.BodyAs<PropertyRecordBody>(types) is { Path: "lockable.lockState" } body && body.Value == WpValue.Enum("unlocked"));
        var order = new[] { At(CommandRecordKinds.Requested), At(CommandRecordKinds.Queued), At(CommandRecordKinds.Dispatched), unlocked, At(CommandRecordKinds.Verified) };
        order.ShouldAllBe(i => i >= 0, string.Join(", ", log.Select(r => r.Envelope.Kind)));
        order.ShouldBeInOrder(SortDirection.Ascending, "requested, queued, dispatched, the effect observed, verified");
        At(CommandRecordKinds.Succeeded).ShouldBeInRange(At(CommandRecordKinds.Dispatched) + 1, At(CommandRecordKinds.Verified) - 1);

        // The observation before the command is before it in the partition too: the lock state the door had when it was requested.
        var before = log.FindLastIndex(At(CommandRecordKinds.Requested), r => r.Envelope.Kind == RecordKinds.Property && r.Envelope.Dev == door
            && r.BodyAs<PropertyRecordBody>(types).Path == _lockState.Value);
        before.ShouldBeGreaterThanOrEqualTo(0, "the door's lock state was observed before the command");
        log[before].BodyAs<PropertyRecordBody>(types).Value.ShouldBe(WpValue.Enum("locked"));
    }

    /// <summary>An embedded simulator with three doors, nothing else; <paramref name="failure"/> applies to every <c>lockable.unlock</c>.</summary>
    private static string Embedded(string? failure) => $$"""
        { "mode": "embedded", "profile": "custom", "doors": 3, "readersPerDoor": 0, "areas": 0, "zonesPerArea": 0, "inputs": 0, "outputs": 0, "analogs": 0,
          "seed": 7, "activity": "calm", "commandLatency": "PT0S"{{(failure is null ? string.Empty : $$""", "failures": [ { "command": "{{Unlock}}", "mode": "{{failure}}", "probability": 1.0 } ]""")}} }
        """;

    private static string? LockState(IStateReader states, DeviceId door) =>
        states.Get(door.Value) is { IsSuccess: true } s && s.Value.Properties.TryGetValue(_lockState, out var p) && p.Value is { } v ? v.AsEnum() : null;

    private static Task UntilAsync(Func<bool> condition, string because) => Eventually.UntilAsync(condition, TestTimeouts.Container, because, ct: Ct);
}
