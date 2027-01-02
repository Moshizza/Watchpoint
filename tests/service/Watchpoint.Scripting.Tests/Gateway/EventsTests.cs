using System.Text.Json;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Configuration;
using Watchpoint.Scripting.Internal.Gateway;
using Xunit;

namespace Watchpoint.Scripting.Tests.Gateway;

/// <summary>Events of scripts (spec SCR §7).</summary>
public sealed class EventsTests : IDisposable
{
    private const string Emit = "events.emit.script";
    private readonly SiteHarness _site = new();

    public EventsTests()
    {
        _site.Rights.GrantAll(_site.Robot, Emit);
        using var document = JsonDocument.Parse("""
            {"key":"doors","eventTypes":{"roomFull":{"title":{"default":"Room is full","fr":"Salle pleine"},"severity":"warning","fields":{
              "count":{"type":"integer","required":true},"share":{"type":"number"},"guest":{"type":"string","personal":true},"open":{"type":"boolean"}}},
              "quiet":{"title":{"default":"Quiet"},"severity":"normal"}}}
            """);
        _site.EventTypes.AddRange(ScriptEventTypes.Read(document.RootElement));
    }

    public void Dispose() => _site.Dispose();

    [Fact(DisplayName = "SCR_U_128: an event is emitted as the script declares it, with the script, its run and the depth")]
    public async Task SCR_U_128_emits()
    {
        var run = new ScriptRun(ScriptRunId.New(), 2);
        var answer = await _site.DispatchAsync(new ScriptApiCall(_site.Script, "doors", 1, _site.Robot, "1", "events.emit",
            """["roomFull",{"count":12,"share":0.5,"guest":"Ana","open":true}]""") { Run = run, EventTypes = _site.EventTypes });
        await _site.AnswerAsync("events.emit", "quiet");

        answer.Value.ShouldBe("null");
        var (id, type, payload, cause) = _site.Events.Emitted[0];
        id.ShouldNotBe(Guid.Empty);
        (type.Kind, type.Severity, type.Title, type.DeviceBound).ShouldBe(("script.doors.roomFull", Severity.Warning, "Room is full", false));
        type.PersonalDataFields.ShouldHaveSingleItem().ShouldBe("guest");
        payload.ShouldBe(new Dictionary<string, WpValue> { ["count"] = WpValue.Int(12), ["share"] = WpValue.Decimal(0.5m), ["guest"] = WpValue.String("Ana"), ["open"] = WpValue.Bool(true) }, ignoreOrder: true);
        cause.ShouldBe(new ScriptCause(ScriptId.From(_site.Script), run.Id, 2));
        (_site.Events.Emitted[1].Type.Kind, _site.Events.Emitted[1].Payload.Count).ShouldBe(("script.doors.quiet", 0));
    }

    [Fact(DisplayName = "SCR_U_129: without the right, undeclared, with another payload or too large, nothing is emitted")]
    public async Task SCR_U_129_refused()
    {
        async Task<(string Code, string Paths)> Said(params object?[] arguments) =>
            await _site.RefusalAsync("events.emit", arguments) is var e ? (e.Code.Value, string.Join(" ", e.FieldErrors.Select(f => f.Path))) : default;

        (await Said("roomEmpty")).ShouldBe((ScriptErrors.ApiInvalidArguments, "/0"));
        (await Said("roomFull")).ShouldBe((ScriptErrors.ApiInvalidArguments, "/1/count"));
        (await Said("roomFull", new { count = 1.5, guest = 7, other = 1 })).ShouldBe((ScriptErrors.ApiInvalidArguments, "/1/count /1/guest /1/other"));
        (await Said("roomFull", new { count = 1, share = 1e300 })).ShouldBe((ScriptErrors.ApiInvalidArguments, "/1/share"));
        (await Said("roomFull", new { count = 1, guest = new { a = 1 } })).Code.ShouldBe(ScriptErrors.ApiInvalidArguments);
        (await Said("roomFull", new { count = 1, guest = new string('x', EventsArea.MaxBytes) })).ShouldBe((ScriptErrors.LimitEventSize, ""));
        _site.Rights.Scopes.TryRemove((_site.Robot, Emit), out _).ShouldBeTrue();
        var refused = await _site.RefusalAsync("events.emit", "quiet");
        (refused.Code.Value, refused.Args["permission"]).ShouldBe((ScriptErrors.ApiForbidden, Emit));

        _site.Events.Emitted.ShouldBeEmpty();
    }

    [Fact(DisplayName = "SCR_U_130: while the log does not answer the node asks again for the same event; a node that lost the lease leaves it open")]
    public async Task SCR_U_130_asks_again()
    {
        _site.Events.Writes = (n, _) => n == 1 ? throw new PipelineException(PipelineErrors.LogUnavailable("test")) : ValueTask.CompletedTask;
        var emitted = _site.AnswerAsync("events.emit", "quiet");
        while (!emitted.IsCompleted)
        {
            _site.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
        }

        await emitted;
        _site.Events.Emitted.Count.ShouldBe(2);
        _site.Events.Emitted.Select(e => e.Id).Distinct().ShouldHaveSingleItem();

        using var lease = new CancellationTokenSource();
        _site.Events.Writes = (_, ct) => new ValueTask(new TaskCompletionSource().Task.WaitAsync(ct));
        var left = _site.Gateway.DispatchAsync(new ScriptApiCall(_site.Script, "doors", 1, _site.Robot, "1", "events.emit", "[\"quiet\"]") { EventTypes = _site.EventTypes }, lease.Token);
        await lease.CancelAsync();
        (await left).Error.Code.Value.ShouldBe(ScriptErrors.ApiNotConfirmed);
        _site.Events.Emitted.Count.ShouldBe(3, "nobody asks for it again");
    }

    [Fact(DisplayName = "SCR_U_131: more than 60 events in a minute are refused and told once; what was refused does not count, and another script has its own")]
    public async Task SCR_U_131_limit()
    {
        for (var i = 0; i < EventsArea.PerMinute; i++)
        {
            await _site.RefusalAsync("events.emit", "other");
            await _site.AnswerAsync("events.emit", "quiet");
        }

        var refused = await _site.RefusalAsync("events.emit", "quiet");
        (refused.Code.Value, refused.Args["max"]).ShouldBe((ScriptErrors.LimitEvents, EventsArea.PerMinute));
        await _site.RefusalAsync("events.emit", "quiet");
        _site.EventLog.Entries.ShouldHaveSingleItem();
        (await _site.DispatchAsync(new ScriptApiCall(Guid.NewGuid(), "other", 1, _site.Robot, "1", "events.emit", "[\"quiet\"]")
            { EventTypes = [_site.EventTypes[1] with { Kind = "script.other.quiet" }] })).IsSuccess.ShouldBeTrue();

        _site.Time.Advance(TimeSpan.FromMinutes(1));
        await _site.AnswerAsync("events.emit", "quiet");
    }
}
