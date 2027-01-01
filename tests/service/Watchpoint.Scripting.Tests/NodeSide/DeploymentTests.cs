using Shouldly;
using Watchpoint.Kernel.Results;
using Watchpoint.Scripting.Contracts;
using Xunit;

namespace Watchpoint.Scripting.Tests.NodeSide;

/// <summary>SCR-U-025…SCR-U-030: deployment of versions (SCR §6).</summary>
public sealed class DeploymentTests
{
    private static string Version(int v) => $$"""
        import { on, storage } from "watchpoint";
        on.event({ path: "doorPosition.forced" }, async (e) => ({ v: {{v}}, e }));
        export function version() { return {{v}}; }
        export async function waitApi() { await storage.get("k"); return {{v}}; }
        """;

    [Fact]
    public async Task SCR_U_025_Top_level_code_must_register_within_its_time_limit()
    {
        await using var node = new NodeHarness();
        var id = Guid.NewGuid();
        await node.DeployAsync(NodeHarness.Script(id, 1, Version(1)));

        var busy = NodeHarness.Script(id, 2, "while (true) {}\nexport const x = 1;", new ScriptLimits { Registration = TimeSpan.FromMilliseconds(300) });
        var result = await node.Manager.DeployAsync(busy, CancellationToken.None);

        result.Error.Code.Value.ShouldBe(ScriptErrors.LimitCpu);
        (await node.InvokeAsync(id, "export:version")).Result.ShouldBe("1");
        node.Manager.GetState(id)!.Version.ShouldBe(1);
    }

    [Fact]
    public async Task SCR_U_026_New_invocations_switch_atomically_to_the_new_version()
    {
        await using var node = new NodeHarness();
        var id = Guid.NewGuid();
        await node.DeployAsync(NodeHarness.Script(id, 1, Version(1)));
        (await node.InvokeAsync(id, "export:version")).Result.ShouldBe("1");

        var deployment = await node.DeployAsync(NodeHarness.Script(id, 2, Version(2)));

        deployment.Version.ShouldBe(2);
        var after = await node.InvokeAsync(id, "export:version");
        after.Result.ShouldBe("2");
        after.Version.ShouldBe(2);
        (await node.InvokeAsync(id, NodeHarness.HandlerOf(deployment), "{\"source\":\"d1\"}")).Result.ShouldBe("{\"v\":2,\"e\":{\"source\":\"d1\"}}");
    }

    [Fact]
    public async Task SCR_U_027_The_old_version_drains_then_is_terminated()
    {
        await using var node = new NodeHarness();
        var id = Guid.NewGuid();
        var release = new TaskCompletionSource<Result<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.Api = _ => release.Task;
        await node.DeployAsync(NodeHarness.Script(id, 1, Version(1)));
        var running = node.InvokeAsync(id, "export:waitApi");
        await NodeHarness.UntilAsync(() => node.Calls.Count == 1);

        await node.DeployAsync(NodeHarness.Script(id, 2, Version(2), new ScriptLimits { Drain = TimeSpan.FromMilliseconds(300) }));
        (await node.InvokeAsync(id, "export:version")).Result.ShouldBe("2");
        release.SetResult("null");

        var finished = await running;
        finished.Result.ShouldBe("1");
        finished.Version.ShouldBe(1);

        // An invocation of the replaced version that does not finish within the drain time is terminated.
        var never = new TaskCompletionSource<Result<string>>();
        node.Api = _ => never.Task;
        var stuck = node.InvokeAsync(id, "export:waitApi");
        await NodeHarness.UntilAsync(() => node.Calls.Count == 2);
        await node.DeployAsync(NodeHarness.Script(id, 3, Version(3)));
        var terminated = await stuck;
        terminated.Error!.Code.Value.ShouldBe(ScriptErrors.Terminated);
        terminated.Version.ShouldBe(2);
    }

    [Fact]
    public async Task SCR_U_028_Storage_and_identity_stay_with_the_script_across_versions()
    {
        await using var node = new NodeHarness();
        var id = Guid.NewGuid();
        await node.DeployAsync(NodeHarness.Script(id, 1, Version(1)));
        await node.InvokeAsync(id, "export:waitApi");
        await node.DeployAsync(NodeHarness.Script(id, 2, Version(2)));
        await node.InvokeAsync(id, "export:waitApi");

        var calls = node.Calls.ToList();
        calls.Select(c => (c.ScriptId, c.Method, c.Arguments)).Distinct().ShouldHaveSingleItem().ShouldBe((id, "storage.get", "[\"k\"]"));
        calls.Select(c => c.Version).ShouldBe([1L, 2L]);
    }

    [Fact]
    public async Task SCR_U_029_Deployment_needs_the_scripting_licence()
    {
        await using var node = new NodeHarness(licensed: false);

        var result = await node.Manager.DeployAsync(NodeHarness.Script(Guid.NewGuid(), 1, Version(1)), CancellationToken.None);

        result.Error.Code.Value.ShouldBe(ScriptErrors.LicenceMissing);
        result.Error.Kind.ShouldBe(ErrorKind.Forbidden);
        node.Host.Launches.ShouldBe(0);
    }

    [Fact]
    public async Task SCR_U_030_Deployment_reports_handlers_and_a_failing_version_keeps_the_previous_one()
    {
        await using var node = new NodeHarness();
        var id = Guid.NewGuid();

        var deployment = await node.DeployAsync(NodeHarness.Script(id, 1, Version(1)));

        deployment.Handlers.ShouldBe(
        [
            $"{{\"id\":\"{NodeHarness.HandlerOf(deployment)}\",\"kind\":\"event\",\"args\":[{{\"path\":\"doorPosition.forced\"}}]}}",
            "{\"id\":\"export:version\",\"kind\":\"export\",\"args\":[\"version\"]}",
            "{\"id\":\"export:waitApi\",\"kind\":\"export\",\"args\":[\"waitApi\"]}",
        ]);

        var throwing = await node.Manager.DeployAsync(NodeHarness.Script(id, 2, "throw new Error('bad top level');"), CancellationToken.None);
        throwing.Error.Code.Value.ShouldBe(ScriptErrors.ScriptError);
        var badImport = await node.Manager.DeployAsync(NodeHarness.Script(id, 3, "import fs from 'fs';"), CancellationToken.None);
        badImport.IsSuccess.ShouldBeFalse();
        var noEntry = await node.Manager.DeployAsync(NodeHarness.Script(id, 4, "") with { Entry = "other.js" }, CancellationToken.None);
        noEntry.Error.Code.Value.ShouldBe(ScriptErrors.ApiInvalidArguments);
        (await node.InvokeAsync(id, "export:version")).Result.ShouldBe("1");

        // Registration happens only in the top-level code.
        await node.DeployAsync(NodeHarness.Script(id, 5, "import { on } from 'watchpoint'; export function late() { on.event({}, () => 1); }"));
        (await node.InvokeAsync(id, "export:late")).Error!.Code.Value.ShouldBe(ScriptErrors.ApiInvalidArguments);

        // A disabled script is removed.
        await node.DeployAsync(NodeHarness.Script(id, 6, Version(6)) with { Enabled = false });
        (await node.InvokeAsync(id, "export:version")).Outcome.ShouldBe(ScriptInvocationOutcome.Refused);
    }
}
