using System.Text.Json;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Gateway;
using Xunit;

namespace Watchpoint.Scripting.Tests.Gateway;

/// <summary>Alarms of scripts (spec SCR §7).</summary>
public sealed class AlarmsTests : IDisposable
{
    private static readonly string[] _states = ["activeResolved", "active"];
    private static readonly string[] _elsewhere = ["Building B"];
    private readonly SiteHarness _site = new();

    public AlarmsTests() => _site.Rights.See(_site.Robot, _site.DoorA);

    public void Dispose() => _site.Dispose();

    [Fact(DisplayName = "SCR_U_120: an alarm is raised for the identity, with the script and its run, as the rule of the script")]
    public async Task SCR_U_120_raises()
    {
        var run = new ScriptRun(ScriptRunId.New(), 2);
        var answer = await _site.DispatchAsync(new ScriptApiCall(_site.Script, "doors", 1, _site.Robot, "1", "alarms.raise",
            """[{"title":"Forced","priority":300,"source":"Main entrance"}]""") { Run = run });

        var asked = _site.Alarms.Asked.ShouldHaveSingleItem();
        JsonDocument.Parse(answer.Value).RootElement.GetProperty("id").GetGuid().ShouldBe(asked.Id.Value);
        (asked.Text, asked.Priority, asked.Device, asked.Identity, asked.ScriptRule).ShouldBe(("Forced", 300, (DeviceId?)_site.DoorA, (UserId?)_site.Robot, "script.doors"));
        (asked.Script, asked.Automation).ShouldBe((new ScriptCause(ScriptId.From(_site.Script), run.Id, 2), null));

        await _site.AnswerAsync("alarms.raise", new { title = "System", priority = 1000 });
        _site.Alarms.Asked[1].Device.ShouldBeNull();
    }

    [Fact(DisplayName = "SCR_U_121: what the identity does not see is not found, a missing right is named, and neither changes anything")]
    public async Task SCR_U_121_refused()
    {
        (await _site.RefusalAsync("alarms.raise", new { title = "x", priority = 1, source = "Back door" })).Code.Value.ShouldBe(ScriptErrors.ApiNotFound);
        (await _site.RefusalAsync("alarms.raise", new { title = "x", priority = 0 })).Code.Value.ShouldBe(ScriptErrors.ApiInvalidArguments);
        _site.Alarms.Asked.ShouldBeEmpty();

        _site.Alarms.Refuses = _ => Error.Forbidden(AlarmErrors.Forbidden, ("permission", AlarmPermissions.RaiseByScript));
        var refused = await _site.RefusalAsync("alarms.raise", new { title = "x", priority = 1 });
        (refused.Code.Value, refused.Args["permission"]).ShouldBe((ScriptErrors.ApiForbidden, AlarmPermissions.RaiseByScript));

        (await _site.RefusalAsync("alarms.acknowledge", "no id")).Code.Value.ShouldBe(ScriptErrors.ApiInvalidArguments);
        _site.Alarms.Changes.ShouldBeEmpty();
        _site.Alarms.Refuses = _ => Error.NotFound(AlarmErrors.NotFound);
        (await _site.RefusalAsync("alarms.acknowledge", Guid.NewGuid().ToString())).Code.Value.ShouldBe(ScriptErrors.ApiNotFound);
    }

    [Fact(DisplayName = "SCR_U_122: a comment, an acknowledgement and a closing are those of the identity, with the script, and without a session")]
    public async Task SCR_U_122_changes()
    {
        var id = AlarmId.New();
        await _site.AnswerAsync("alarms.comment", new { id = id.ToString() }, "seen");
        await _site.AnswerAsync("alarms.acknowledge", id.ToString());
        await _site.AnswerAsync("alarms.close", id.ToString(), new { report = "shut" });
        await _site.AnswerAsync("alarms.close", id.ToString());

        _site.Alarms.Changes.Select(c => (c.What, c.Alarm, c.Text)).ShouldBe([("comment", id, "seen"), ("acknowledge", id, null), ("finish", id, "shut"), ("finish", id, null)]);
        _site.Alarms.Changes.ShouldAllBe(c => c.Actor.User == _site.Robot && c.Actor.Session == null && c.Actor.Script!.Id == ScriptId.From(_site.Script));
        _site.Alarms.Changes.Select(c => c.Actor.Request).Distinct().Count().ShouldBe(4);
    }

    [Fact(DisplayName = "SCR_U_123: while the log does not answer the node asks again for the same alarm and the same change")]
    public async Task SCR_U_123_asks_again()
    {
        _site.Alarms.Refuses = n => n == 1 ? PipelineErrors.OperationNotConfirmed() : null;
        await UntilAsync(_site.AnswerAsync("alarms.raise", new { title = "Forced", priority = 300 }));
        await UntilAsync(_site.AnswerAsync("alarms.comment", Guid.NewGuid().ToString(), "seen"));

        _site.Alarms.Asked.Count.ShouldBe(2);
        _site.Alarms.Asked.Select(a => a.Id).Distinct().ShouldHaveSingleItem();
        _site.Alarms.Changes.Count.ShouldBe(2);
        _site.Alarms.Changes.Select(c => c.Actor.Request).Distinct().ShouldHaveSingleItem().ShouldNotBeNull();
    }

    [Fact(DisplayName = "SCR_U_124: more than 20 alarms in a minute are counted in the last open one that is at least as urgent, and told once")]
    public async Task SCR_U_124_counts()
    {
        for (var i = 0; i < AlarmRates.PerMinute; i++)
        {
            await RaiseAsync(300);
        }

        var last = _site.Alarms.Asked[^1].Id;
        (await RaiseAsync(300)).ShouldBe(last.Value);
        (await RaiseAsync(500)).ShouldBe(last.Value);
        _site.AlarmLog.Entries.Count(e => e.Contains(ScriptErrors.LimitAlarms, StringComparison.Ordinal)).ShouldBe(1);

        // An urgent one is never hidden in a less urgent one, and a closed one counts nothing.
        (await RaiseAsync(299)).ShouldBe(_site.Alarms.Asked[^1].Id.Value);
        (await RaiseAsync(299)).ShouldBe(_site.Alarms.Asked[^2].Id.Value);
        foreach (var id in _site.Alarms.Alarms.Keys.ToList())
        {
            _site.Alarms.Alarms[id] = _site.Alarms.Alarms[id] with { State = AlarmState.Closed };
        }

        (await RaiseAsync(300)).ShouldBe(_site.Alarms.Asked[^1].Id.Value);

        _site.Time.Advance(TimeSpan.FromMinutes(1));
        await RaiseAsync(300);
        _site.Alarms.Asked[^1].CountedIn.ShouldBeNull();
    }

    [Fact(DisplayName = "SCR_U_125: without an open one to count them in, no more than 40 are raised in a minute; another script has its own limit")]
    public async Task SCR_U_125_most()
    {
        for (var i = 0; i < AlarmRates.Most; i++)
        {
            (await RaiseAsync(900 - i)).ShouldBe(_site.Alarms.Asked[^1].Id.Value);
        }

        var refused = await _site.RefusalAsync("alarms.raise", new { title = "Forced", priority = 1 });
        (refused.Code.Value, refused.Args["max"]).ShouldBe((ScriptErrors.LimitAlarms, AlarmRates.Most));
        _site.Alarms.Asked.Count.ShouldBe(AlarmRates.Most);

        (await _site.DispatchAsync(new ScriptApiCall(Guid.NewGuid(), "other", 1, _site.Robot, "1", "alarms.raise", """[{"title":"x","priority":1}]"""))).IsSuccess.ShouldBeTrue();
    }

    [Fact(DisplayName = "SCR_U_125: a refused alarm does not use up the limit")]
    public async Task SCR_U_125_refused_ones()
    {
        _site.Alarms.Refuses = n => n <= AlarmRates.PerMinute ? Error.Forbidden(AlarmErrors.Forbidden) : null;
        for (var i = 0; i < AlarmRates.PerMinute; i++)
        {
            await _site.RefusalAsync("alarms.raise", new { title = "x", priority = 300 });
        }

        await RaiseAsync(300);
        await RaiseAsync(300);
        _site.Alarms.Asked.ShouldAllBe(a => a.CountedIn == null);
    }

    [Fact(DisplayName = "SCR_U_127: what writes into the log costs more than a call that only reads")]
    public async Task SCR_U_127_cost()
    {
        var id = Guid.NewGuid().ToString();
        for (var i = 0; i < 200; i++)
        {
            await _site.AnswerAsync("alarms.comment", id, "seen");
        }

        (await _site.RefusalAsync("alarms.comment", id, "seen")).Code.Value.ShouldBe(ScriptErrors.LimitCalls);
        _site.Alarms.Changes.Count.ShouldBe(200);
    }

    [Fact(DisplayName = "SCR_U_126: the query asks with the sight of the identity, and answers titles in its language")]
    public async Task SCR_U_126_query()
    {
        _site.Rights.Grant(_site.Robot, AlarmPermissions.View, _site.DoorA);
        _site.Alarms.Alarms[AlarmId.New()] = FakeAlarms.New(AlarmId.New(), "Main entrance", 300, _site.DoorA);
        _site.Alarms.Alarms[AlarmId.New()] = FakeAlarms.New(AlarmId.New(), "Log", 200, null) with { RuleKey = "script.doors" };

        var all = await _site.AnswerAsync("alarms.query", new { minPriority = 100, maxPriority = 400, states = _states });
        all.EnumerateArray().Select(a => (a.GetProperty("title").GetString(), a.GetProperty("rule").GetString(), a.GetProperty("state").GetString(), a.GetProperty("source").GetProperty("kind").GetString()))
            .ShouldBe([("en: Log", "script.doors", "active", "system"), ("en: Main entrance", "forced", "active", "device")]);
        all[1].GetProperty("source").GetProperty("name").GetString().ShouldBe("Main entrance");
        var (filter, scope) = _site.Alarms.Query!.Value;
        (filter.ForUser, filter.MinPriority, filter.MaxPriority, scope.IsEverything).ShouldBe((_site.Robot, 100, 400, false));
        filter.States.ShouldBe([AlarmState.ActiveResolved, AlarmState.Active]);
        scope.Devices.ShouldBe([_site.DoorA]);

        (await _site.AnswerAsync("alarms.query", new { rule = "script.doors" })).GetArrayLength().ShouldBe(1);
        (await _site.AnswerAsync("alarms.query", new { limit = 1 })).GetArrayLength().ShouldBe(1);
        (await _site.AnswerAsync("alarms.query")).GetArrayLength().ShouldBe(2);

        // A place that it does not see, and an empty list, are never "everywhere".
        (await _site.RefusalAsync("alarms.query", new { locations = _elsewhere })).Code.Value.ShouldBe(ScriptErrors.ApiNotFound);
        (await _site.RefusalAsync("alarms.query", new { locations = Array.Empty<string>() })).Code.Value.ShouldBe(ScriptErrors.ApiInvalidArguments);
        (await _site.RefusalAsync("alarms.query", new { states = Array.Empty<string>() })).Code.Value.ShouldBe(ScriptErrors.ApiInvalidArguments);
    }

    [Fact(DisplayName = "SCR_U_126: more than 1,000 alarms are refused, unless the script asks for fewer")]
    public async Task SCR_U_126_too_many()
    {
        for (var i = 0; i <= AlarmsArea.MaxAlarms; i++)
        {
            _site.Alarms.Alarms[AlarmId.New()] = FakeAlarms.New(AlarmId.New(), "x", 300, null);
        }

        (await _site.RefusalAsync("alarms.query")).Code.Value.ShouldBe(ScriptErrors.ApiTooManyResults);
        (await _site.AnswerAsync("alarms.query", new { limit = AlarmsArea.MaxAlarms })).GetArrayLength().ShouldBe(AlarmsArea.MaxAlarms);
    }

    private async Task<Guid> RaiseAsync(int priority)
    {
        // The rate of calls is another limit.
        _site.Time.Advance(TimeSpan.FromMilliseconds(100));
        return (await _site.AnswerAsync("alarms.raise", new { title = "Forced", priority })).GetProperty("id").GetGuid();
    }

    private async Task UntilAsync(Task answer)
    {
        while (!answer.IsCompleted)
        {
            _site.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
        }

        await answer;
    }
}
