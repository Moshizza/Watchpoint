using Shouldly;
using Watchpoint.Kernel.Values;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Tests.NodeSide;
using Xunit;

namespace Watchpoint.Scripting.Tests.Gateway;

/// <summary>The script API as a script sees it: the real runtime in V8 over the real gateway (spec SCR §7, tests SCR-U-039, 040).</summary>
public sealed class ScriptSideTests
{
    [Fact(DisplayName = "SCR_U_039: a device has methods that ask again, and can be handed back")]
    public async Task SCR_U_039_devices()
    {
        using var site = new SiteHarness();
        await using var node = new NodeHarness { Api = site.DispatchAsync };
        site.Rights.GrantAll(site.Robot, "operate.devices.view");
        site.States.Set(site.DoorA, "doorPosition.position", WpValue.Enum("open"));
        await node.DeployAsync(Script(site, 1, """
            import { devices } from "watchpoint";
            export async function look() {
              const door = await devices.get("Main entrance");
              const again = await devices.get(door);
              const [camera] = await door.linked("cameraViews");
              const back = await camera.linked("cameraViews");
              const found = await devices.find({ devices: [door, camera] });
              return [again.name, await door.prop("doorPosition.position"), (await door.state()).overall, camera.name, back[0].name, found.length, Object.keys(door).includes("state")];
            }
            """));

        (await node.InvokeAsync(site.Script, "export:look")).Result.ShouldBe("""["Main entrance","open","normalActive","Camera 1","Main entrance",2,false]""");
    }

    [Fact(DisplayName = "SCR_U_039: a refused call throws a WatchpointError with code, text and details")]
    public async Task SCR_U_039_errors()
    {
        using var site = new SiteHarness();
        await using var node = new NodeHarness { Api = site.DispatchAsync };
        await node.DeployAsync(Script(site, 1, """
            import { devices, WatchpointError } from "watchpoint";
            export async function look() {
              const seen = [];
              for (const query of [() => devices.get("Main entrance"), () => devices.find({ text: 5 })]) {
                try { await query(); } catch (e) { seen.push([e instanceof WatchpointError, e.code, e.message, e.details]); }
              }
              return seen;
            }
            """));

        (await node.InvokeAsync(site.Script, "export:look")).Result.ShouldBe(
            """[[true,"scr.api.not_found","\"Main entrance\" was not found, or the identity of the script may not see it.",{"name":"Main entrance"}],"""
            + """[true,"scr.api.invalid_arguments","The arguments of the script call are not valid. (/0/text: common.value.invalid_format)","""
            + """{"fields":[{"path":"/0/text","code":"common.value.invalid_format"}]}]]""");
    }

    [Fact(DisplayName = "SCR_U_040: each version acts as its own identity, also while it finishes after a newer one took over")]
    public async Task SCR_U_040_versions()
    {
        using var site = new SiteHarness();
        var other = site.Users.Add(Identity.Contracts.UserKind.Script);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var node = new NodeHarness
        {
            Api = async call =>
            {
                if (call.Method == "time.inSchedule")
                {
                    await go.Task;
                    return "true";
                }

                return $$"""{"id":"{{call.Identity}}"}""";
            },
        };

        // The code outside of functions may make calls while the version loads.
        const string code = """
            import { devices, time } from "watchpoint";
            const loaded = (await devices.get("a")).id;
            export async function look(wait) {
              if (wait) await time.inSchedule("night");
              const now = (await devices.get("a")).id;
              return [loaded, now];
            }
            """;
        await node.DeployAsync(Script(site, 1, code));
        var first = node.InvokeAsync(site.Script, "export:look", "true");
        await NodeHarness.UntilAsync(() => node.Calls.Any(c => c.Method == "time.inSchedule"));
        await node.DeployAsync(Script(site, 2, code) with { Identity = other });

        (await node.InvokeAsync(site.Script, "export:look", "false")).Result.ShouldBe($"""["{other}","{other}"]""");
        go.SetResult();
        (await first).Result.ShouldBe($"""["{site.Robot}","{site.Robot}"]""");
        node.Calls.Select(c => (c.Version, c.Identity)).Distinct().ShouldBe([(1, site.Robot), (2, other)], ignoreOrder: true);

        // The calls of the code outside of functions belong to no invocation.
        node.Calls.Count(c => c.InvocationId.Length == 0).ShouldBe(2);
    }

    private static ScriptDocument Script(SiteHarness site, long version, string code) => NodeHarness.Script(site.Script, version, code) with { Identity = site.Robot };
}
