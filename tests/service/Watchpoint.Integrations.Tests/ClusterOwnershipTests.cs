using Shouldly;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Testing;
using Watchpoint.Testing.Async;

namespace Watchpoint.Integrations.Tests;

/// <summary>Connections in a cluster (spec CLU §5–§6, CLU-U-024, CLU-U-030).</summary>
public sealed class ClusterOwnershipTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_U_024_A_command_runs_only_with_the_connections_current_lease_token()
    {
        var ownership = new TestWorkOwnership();
        await using var h = new ConnectionHarness { Ownership = ownership };
        var id = await h.CreateAsync();
        var server = h.Registry.AddServer(id, "root");
        h.Registry.AddDevice(server, "d1");
        h.Registry.AddDevice(server, "d2");
        ownership.Gain(id, 50);
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var channel = h.Manager;
        var deadline = h.Clock.GetUtcNow().AddSeconds(5);

        (await channel.ExecuteAsync(id, ConnectionRuntimeTests.Command("d1", deadline), 50, Ct)).Outcome.ShouldBe(CommandOutcome.Succeeded);
        foreach (var token in new ulong?[] { 49, 51, null })
        {
            var refused = await channel.ExecuteAsync(id, ConnectionRuntimeTests.Command("d1", deadline), token, Ct);
            refused.Failure.ShouldBe(FailureCategory.ConnectionDown);
            refused.Message!.Key.ShouldBe("cluster.fence.stale_token");
        }

        var batch = await channel.ExecuteBatchAsync(id, [ConnectionRuntimeTests.Command("d1", deadline), ConnectionRuntimeTests.Command("d2", deadline)], 49, Ct);
        batch.ShouldAllBe(r => r.Message!.Key == "cluster.fence.stale_token");

        // Another node took the connection: the old owner refuses even its former token.
        ownership.Lose(id);
        ownership.HeldElsewhere(id, 60);
        (await channel.ExecuteAsync(id, ConnectionRuntimeTests.Command("d1", deadline), 50, Ct)).Message!.Key.ShouldBe("cluster.fence.stale_token");
    }

    [Fact]
    public async Task CLU_U_030_The_connection_manager_runs_only_owned_connections_and_follows_ownership_changes()
    {
        var ownership = new TestWorkOwnership();
        await using var h = new ConnectionHarness { Ownership = ownership };
        var id = await h.CreateAsync();
        var disabled = await h.CreateAsync("Disabled", startNow: false);
        ownership.Declared.ShouldBe([id]);

        await h.Manager.ActivateAsync(Ct);
        h.Manager.GetStatus(id).State.ShouldBe(ConnectionState.Configured);
        h.Host.Created.ShouldBeEmpty();

        ownership.Gain(id, 7);
        await h.WaitForAsync(id, ConnectionState.Connected);

        ownership.Lose(id);
        await h.WaitForAsync(id, ConnectionState.Configured);
        h.Manager.GetStatus(id).State.ShouldBe(ConnectionState.Configured);

        (await h.Manager.DeleteAsync(disabled, deleteDevices: false, ConnectionHarness.Ctx, Ct)).IsSuccess.ShouldBeTrue();
        ownership.Declared.ShouldBe([id]);
    }

    [Fact]
    public async Task CLU_U_072_A_handover_of_a_connection_waits_until_its_connector_has_stopped()
    {
        var ownership = new TestWorkOwnership();
        await using var h = new ConnectionHarness { Ownership = ownership };
        var id = await h.CreateAsync();
        await h.Manager.ActivateAsync(Ct);
        ownership.Gain(id, 7);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var stopping = new TaskCompletionSource();
        h.Host.Created[^1].OnStop = (_, _) => new ValueTask(stopping.Task);

        var handover = ownership.HandOverAsync(id, Ct);
        await h.WaitForAsync(id, ConnectionState.Stopping);
        handover.IsCompleted.ShouldBeFalse();
        stopping.SetResult();
        await handover.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        h.Manager.GetStatus(id).State.ShouldBe(ConnectionState.Configured);

        // It can come back.
        ownership.Gain(id, 9);
        await h.WaitForAsync(id, ConnectionState.Connected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IRT_U_150_A_command_under_way_ends_before_the_connector_stops_or_its_outcome_is_unknown(bool answers)
    {
        var ownership = new TestWorkOwnership();
        await using var h = new ConnectionHarness { Ownership = ownership };
        var id = await h.CreateAsync();
        h.Registry.AddDevice(h.Registry.AddServer(id, "root"), "d1");
        await h.Manager.ActivateAsync(Ct);
        ownership.Gain(id, 7);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var given = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<ConnectorCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Host.Created[^1].OnExecute = async (_, ct) =>
        {
            given.TrySetResult();
            return await answer.Task.WaitAsync(ct);
        };
        var command = h.Manager.ExecuteAsync(id, ConnectionRuntimeTests.Command("d1", h.Clock.GetUtcNow().AddSeconds(30)), 7, Ct).AsTask();
        await given.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        var handover = ownership.HandOverAsync(id, Ct);
        await h.WaitForAsync(id, ConnectionState.Stopping);
        (await h.Manager.ExecuteAsync(id, ConnectionRuntimeTests.Command("d1", h.Clock.GetUtcNow().AddSeconds(30)), 7, Ct)).Message!.Key
            .ShouldBe("cluster.fence.stale_token", "nothing new is sent");
        command.IsCompleted.ShouldBeFalse();
        if (answers)
        {
            answer.SetResult(ConnectorCommandResult.Succeeded());
            (await command.WaitAsync(TimeSpan.FromSeconds(10), Ct)).Outcome.ShouldBe(CommandOutcome.Succeeded);
        }
        else
        {
            await Eventually.UntilAsync(
                () =>
                {
                    h.Clock.Advance(TimeSpan.FromSeconds(1));
                    return command.IsCompleted;
                },
                ct: Ct);
            (await command).Message!.Key.ShouldBe(CommandNotDone.Interrupted, "it may have reached the system");
        }

        await handover.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IRT_U_151_A_command_that_waits_at_the_gate_when_the_connector_stops_was_not_given_to_it(bool moves)
    {
        var ownership = new TestWorkOwnership();
        await using var h = new ConnectionHarness { Ownership = ownership };
        var id = await h.CreateAsync();
        h.Registry.AddDevice(h.Registry.AddServer(id, "root"), "d1");
        await h.Manager.ActivateAsync(Ct);
        ownership.Gain(id, 7);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var connector = h.Host.Created[^1];
        var places = connector.Context.Gate.MaxConcurrency;
        var given = 0;
        var full = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connector.OnExecute = async (_, ct) =>
        {
            if (Interlocked.Increment(ref given) == places)
            {
                full.TrySetResult();
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, h.Clock, ct);
            return ConnectorCommandResult.Succeeded();
        };
        Task<ConnectorCommandResult> Send() => h.Manager.ExecuteAsync(id, ConnectionRuntimeTests.Command("d1", h.Clock.GetUtcNow().AddSeconds(30)), 7, Ct).AsTask();
        var inside = Enumerable.Range(0, places).Select(_ => Send()).ToList();
        await full.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var waiting = Send();

        var stop = moves ? ownership.HandOverAsync(id, Ct) : h.Manager.StopAsync(id, Ct);
        await Eventually.UntilAsync(
            () =>
            {
                h.Clock.Advance(TimeSpan.FromSeconds(1));
                return waiting.IsCompleted && inside.TrueForAll(c => c.IsCompleted);
            },
            ct: Ct);

        (await waiting).Message!.Key.ShouldBe(moves ? CommandNotDone.NotGiven : "connectionDown", "the next node sends it, if there is one");
        foreach (var command in inside)
        {
            (await command).Message!.Key.ShouldBe(CommandNotDone.Interrupted);
        }

        given.ShouldBe(places);
        await stop.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }
}
