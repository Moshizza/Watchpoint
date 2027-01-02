using Shouldly;
using Watchpoint.Scripting.Internal.Host;
using Watchpoint.Scripting.Tests.NodeSide;
using Xunit;

namespace Watchpoint.Scripting.Tests.Objects;

/// <summary>Whether the site uses scripts, for the licence (LIC §6).</summary>
[Trait("layer", "U")]
[Trait("spec", "SCR")]
public sealed class PublishedScriptsTests
{
    [Fact]
    public async Task SCR_U_182_Scripts_are_used_when_one_is_switched_on_and_run_where_the_node_may_run_them()
    {
        await using var node = new NodeHarness();
        var store = new FakeScripts();
        var scripts = new PublishedScripts(store, node.Manager);
        (await scripts.AnyEnabledAsync(CancellationToken.None)).ShouldBeFalse();

        var id = Guid.NewGuid();
        store.Put(id, "a", 1, "", enabled: false);
        (await scripts.AnyEnabledAsync(CancellationToken.None)).ShouldBeFalse();
        store.Put(id, "a", 2, "");
        (await scripts.AnyEnabledAsync(CancellationToken.None)).ShouldBeTrue();

        // Another node may run them.
        scripts.RunHere.ShouldBeNull();
        using var held = new CancellationTokenSource();
        node.Manager.Hold(held.Token);
        scripts.RunHere.ShouldBe(false);
        await node.DeployAsync(NodeHarness.Script(id, 2, ""));
        scripts.RunHere.ShouldBe(true);
        await held.CancelAsync();
        scripts.RunHere.ShouldBeNull();
    }
}
