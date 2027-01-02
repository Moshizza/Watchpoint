using Shouldly;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Gateway;
using Watchpoint.Scripting.Internal.Triggers;
using Watchpoint.Scripting.Tests.Gateway;
using Watchpoint.Scripting.Tests.NodeSide;
using Xunit;

namespace Watchpoint.Scripting.Tests.Triggers;

/// <summary>How the log is read for scripts, with the real script host (SCR §8).</summary>
[Trait("layer", "U")]
[Trait("spec", "SCR")]
public sealed class FollowerTests : IAsyncLifetime
{
    private const string Main = "import { on, events } from 'watchpoint';\n";

    private readonly TriggerTable _table = new(new ScriptSchemas(), new FakeLogger<TriggerTable>());
    private readonly FakeLog _log = new();
    private readonly FakeLogger<TriggerFollower> _told = new();
    private readonly NodeHarness _node;
    private readonly TriggerHarness _h;
    private readonly TriggerFollower _follower;

    public FollowerTests()
    {
        _node = new NodeHarness(triggers: _table);
        _h = new TriggerHarness(_node.Manager, _table);
        _h.Site.Rights.GrantAll(_h.Site.Robot, "admin.systemEvents.view");
        _h.Site.Rights.GrantAll(_h.Site.Robot, "operate.devices.view");
        _follower = new TriggerFollower(_table, _h.Matcher, _log, _h.Records, _node.Time, _told);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _follower.StartAsync(Ct);

    public async ValueTask DisposeAsync()
    {
        await _follower.StopAsync(CancellationToken.None);
        _follower.Dispose();
        await _node.DisposeAsync();
        _h.Dispose();
    }

    private ScriptDocument Script(string code, long version = 1, Guid? id = null) => NodeHarness.Script(id ?? Guid.NewGuid(), version, Main + code) with { Identity = _h.Site.Robot };

    private void Emit(string path, ScriptCause? cause = null) => _log.Write(_h.Record(HistoryRecordKinds.SysEvent, new SysEventBody(path, new Dictionary<string, WpValue>()), null, cause));

    private Task ReadsAsync(int readings) => NodeHarness.UntilAsync(() => _log.Readings.Count >= readings);

    private int Told(string words) => _told.Entries.Count(e => e.Contains(words, StringComparison.Ordinal));

    private string[] Said() => [.. _node.Calls.Where(c => c.Method == "events.emit").Select(c => System.Text.Json.JsonDocument.Parse(c.Arguments).RootElement[0].GetString()!)];

    [Fact]
    public async Task SCR_U_144_The_log_is_read_only_while_a_script_listens_and_from_its_end()
    {
        Emit("a.before");
        _log.Readings.ShouldBeEmpty();
        var script = Script("on.event({ path: ['a.before', 'a.now', 'a.later'] }, (e) => events.emit(e.path));");
        await _node.DeployAsync(script);
        await ReadsAsync(2); // the log of the devices and that of the system
        Emit("a.now");
        await NodeHarness.UntilAsync(() => Said().Length == 1);

        // Another script wants more kinds: the reading goes on where it was.
        var second = Script("on.property({ scope: { types: ['ac.door'] }, property: 'doorPosition.position' }, () => {});");
        await _node.DeployAsync(second);
        await ReadsAsync(3);
        _log.Readings.Last().From.ShouldNotBeNull();
        _log.Readings.Last().Kinds.ShouldBe([RecordKinds.Event, RecordKinds.Property, HistoryRecordKinds.SysEvent]);

        // Nobody listens: what happens then starts nothing later.
        await _node.Manager.UndeployAsync(script.ScriptId, Ct);
        await _node.Manager.UndeployAsync(second.ScriptId, Ct);
        await NodeHarness.UntilAsync(() => Told("any more") == 2);
        Emit("a.before");
        await _node.DeployAsync(script with { Version = 2 });
        await NodeHarness.UntilAsync(() => Told("listen to") == 4);
        Emit("a.later");
        await NodeHarness.UntilAsync(() => Said().Contains("a.later"));
        Said().ShouldBe(["a.now", "a.later"]);
    }

    [Fact]
    public async Task SCR_U_145_What_waits_goes_to_the_same_handler_after_a_restart_and_in_the_next_version_or_to_none()
    {
        var goOn = new TaskCompletionSource<Result<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _node.Api = call => call.Arguments.Contains("wait", StringComparison.Ordinal) ? goOn.Task : Task.FromResult<Result<string>>("null");
        const string Two = "on.event({ path: 'a.two' }, () => events.emit('two1'));";
        var script = Script("on.event({ path: 'a.one' }, () => events.emit('one1'));\n" + Two + "\non.event({ path: 'a.wait' }, () => events.emit('wait'));") with
        {
            Limits = new ScriptLimits { MaxConcurrent = 1 },
        };
        await _node.DeployAsync(script);
        await ReadsAsync(2);

        // The script host ends; it is started again when the clock of the node goes on.
        _node.Host.Current.Kill();
        await NodeHarness.UntilAsync(() => _node.Manager.GetState(script.ScriptId) is { Deployed: false });
        Emit("a.one");
        Emit("a.two");
        await NodeHarness.UntilAsync(() => _node.Manager.GetState(script.ScriptId)!.Buffered == 2);
        _node.Time.Advance(TimeSpan.FromSeconds(1));
        await NodeHarness.UntilAsync(() => Said().Length == 2);
        Said().ShouldBe(["one1", "two1"]);

        // Two calls wait behind a run. The next version has its handlers in another order, and one of them no more.
        Emit("a.wait");
        await NodeHarness.UntilAsync(() => Said().Contains("wait"));
        Emit("a.one");
        Emit("a.two");
        await NodeHarness.UntilAsync(() => _h.Calls.Waiting(script.ScriptId) == 3);
        await _node.DeployAsync(script with { Version = 2, Modules = [new ScriptModuleSource("main.js", Main + "on.event({ path: 'a.three' }, () => events.emit('three2'));\n" + Two.Replace("two1", "two2", StringComparison.Ordinal))] });
        goOn.SetResult("null");
        await NodeHarness.UntilAsync(() => _h.Calls.Waiting(script.ScriptId) == 0);
        Said().ShouldBe(["one1", "two1", "wait", "two2"]);
        _node.Manager.GetState(script.ScriptId)!.RecentFailures.ShouldBe(0);
    }

    [Fact]
    public async Task SCR_U_146_Two_scripts_that_start_each_other_end_at_the_limit_also_with_a_timer_between()
    {
        // What they emit is in the log, with the run that caused it.
        _node.Api = call =>
        {
            Emit(System.Text.Json.JsonDocument.Parse(call.Arguments).RootElement[0].GetString()!, new ScriptCause(Watchpoint.Kernel.Ids.ScriptId.From(call.ScriptId), call.Run?.Id, call.Run?.Depth ?? call.Depth));
            return Task.FromResult<Result<string>>("null");
        };
        await _node.DeployAsync(Script("on.event({ path: 'a.ping' }, () => events.emit('a.pong'));"));
        await _node.DeployAsync(Script("on.event({ path: 'a.pong' }, () => { setTimeout(() => events.emit('a.ping'), 1); });"));
        await ReadsAsync(2);
        Emit("a.ping");
        await NodeHarness.UntilAsync(() => _h.CallLog.Entries.Any(e => e.Contains(ScriptErrors.LimitChain, StringComparison.Ordinal)));
        Said().Length.ShouldBe(TriggerCalls.MaxDepth);
    }

    [Fact]
    public async Task SCR_U_148_A_fault_nobody_thought_of_does_not_end_the_reading()
    {
        await _node.DeployAsync(Script("on.event({ path: 'a.now' }, (e) => events.emit(e.path));"));
        await ReadsAsync(2);
        _log.Fail(new FormatException("test"));
        await NodeHarness.UntilAsync(() => Told("could not be read") == 1);
        Emit("a.now");
        await NodeHarness.UntilAsync(() =>
        {
            _node.Time.Advance(TimeSpan.FromSeconds(1));
            return Said().Length == 1;
        });
        _follower.ExecuteTask!.IsCompleted.ShouldBeFalse();
    }
}
