using Shouldly;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Commands.Tests;

/// <summary>Command dispatch in a cluster: every call carries the connection's current lease token (spec CLU §5, CLU-U-023).</summary>
[Trait("layer", "U")]
[Trait("spec", "CLU")]
public sealed class ClusterFencingTests : IAsyncDisposable
{
    private readonly TestWorkOwnership _ownership = new();
    private readonly CommandsHarness _h;

    public ClusterFencingTests() => _h = new CommandsHarness(dispatch: true, ownership: _ownership);

    public ValueTask DisposeAsync() => _h.DisposeAsync();

    [Fact]
    public async Task CLU_U_023_Dispatch_passes_the_connections_current_lease_token_to_the_connector_channel()
    {
        _ownership.Gain(_h.Connection, 41);
        var first = await QueueAsync(_h.Door);
        await UntilCallsAsync(1);
        _h.Channel.Complete(first.Value, ConnectorCommandResult.Succeeded());

        // The lease moved away and came back with a new revision: the next call carries the new token.
        _ownership.Lose(_h.Connection);
        _ownership.Gain(_h.Connection, 42);
        var second = await QueueAsync(_h.Door);
        await UntilCallsAsync(2);
        _h.Channel.Complete(second.Value, ConnectorCommandResult.Succeeded());

        // Not owned here any more: the command waits for the node that has the connection next (CMD §7.2).
        await Eventually.UntilAsync(() => _h.Command(second).CompletedAt is not null, ct: TestContext.Current.CancellationToken);
        _ownership.Lose(_h.Connection);
        var third = await QueueAsync(_h.Door);
        _ownership.Gain(_h.Connection, 43);
        await UntilCallsAsync(3);
        _h.Channel.Complete(third.Value, ConnectorCommandResult.Succeeded());

        _h.Channel.Fences.ShouldBe([41UL, 42UL, 43UL]);
    }

    private async Task<CommandId> QueueAsync(DeviceId door)
    {
        var accepted = await _h.AcceptAsync(_h.Request(target: door));
        return accepted.Id;
    }

    private Task UntilCallsAsync(int count) =>
        Eventually.UntilAsync(() => _h.Channel.Calls.Count >= count, because: $"{count} connector calls expected, saw {_h.Channel.Calls.Count}",
            ct: TestContext.Current.CancellationToken);
}
