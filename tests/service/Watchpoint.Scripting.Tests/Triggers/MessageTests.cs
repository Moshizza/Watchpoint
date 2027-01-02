using System.Text.Json;
using Shouldly;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Ids;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Gateway;
using Watchpoint.Scripting.Tests.Gateway;
using Xunit;

namespace Watchpoint.Scripting.Tests.Triggers;

/// <summary>Messages between scripts (SCR §7).</summary>
[Trait("layer", "U")]
[Trait("spec", "SCR")]
public sealed class MessageTests : IDisposable
{
    private readonly TriggerHarness _h = new();
    private readonly FakeLogger<MessagesArea> _log = new();
    private readonly SiteHarness _site;

    public MessageTests() => _site = new SiteHarness(new MessagesArea(_h.Table, new Lazy<Internal.Triggers.TriggerCalls>(() => _h.Calls), _h.Site.Time, _log));

    public void Dispose()
    {
        _site.Dispose();
        _h.Dispose();
    }

    private async Task<Result<string>> PublishAsync(ScriptDocument from, string channel, object? payload, int depth = 1) => await _site.DispatchAsync(
        new ScriptApiCall(from.ScriptId, from.Key, 1, _site.Robot, "1", "messages.publish", JsonSerializer.Serialize(new[] { channel, payload })) { Run = new ScriptRun(ScriptRunId.New(), depth) });

    [Fact]
    public async Task SCR_U_153_A_message_starts_every_other_script_on_its_channel()
    {
        var sender = _h.Script(("message", "doors"));
        _h.Script(("message", "doors"), ("message", "cameras"), ("message", "doors"));
        _h.Script(("message", "Doors"));

        (await PublishAsync(sender, "doors", new { open = 2 }, depth: 3)).Value.ShouldBe("null");

        var started = _h.Host.Take();
        started.Select(s => (s.Handler, s.Depth)).ShouldBe([("h0", 4), ("h2", 4)]);
        started[0].Told.GetRawText().ShouldBe($$$"""{"time":"2026-12-24T12:00:00.000Z","channel":"doors","from":"{{{sender.Key}}}","payload":{"open":2}}""");

        // Nobody listens: that is no failure. And a chain ends where every chain ends.
        (await PublishAsync(sender, "nobody", null)).IsSuccess.ShouldBeTrue();
        (await PublishAsync(sender, "doors", null, Internal.Triggers.TriggerCalls.MaxDepth)).IsSuccess.ShouldBeTrue();
        _h.Host.Take().ShouldBeEmpty();
    }

    [Fact]
    public async Task SCR_U_154_A_message_that_is_too_large_or_one_too_many_reaches_nobody()
    {
        var sender = _h.Script(("message", "x"));
        _h.Script(("message", "doors"));
        // Two quotes belong to the text.
        var large = await PublishAsync(sender, "doors", new string('x', MessagesArea.MaxBytes - 1));
        (large.Error.Code.Value, large.Error.Args["kilobytes"]).ShouldBe((ScriptErrors.LimitMessageSize, 64));
        (await PublishAsync(sender, "", 1)).Error.Code.Value.ShouldBe(ScriptErrors.ApiInvalidArguments);
        _h.Host.Take().ShouldBeEmpty();
        (await PublishAsync(sender, "doors", new string('x', MessagesArea.MaxBytes - 2))).IsSuccess.ShouldBeTrue();

        for (var i = 1; i < MessagesArea.AtOnce; i++)
        {
            (await PublishAsync(sender, "doors", i)).IsSuccess.ShouldBeTrue();
        }

        _h.Host.Take().Count.ShouldBe(MessagesArea.AtOnce);
        var refused = await PublishAsync(sender, "doors", 0);
        (refused.Error.Code.Value, refused.Error.Args["max"]).ShouldBe((ScriptErrors.LimitMessages, MessagesArea.PerMinute));
        await PublishAsync(sender, "doors", 0);
        _h.Host.Take().ShouldBeEmpty();
        _log.Entries.ShouldHaveSingleItem();

        (await PublishAsync(_h.Script(("message", "y")), "doors", 0)).IsSuccess.ShouldBeTrue("each script has its own limit");
        _h.Site.Time.Advance(TimeSpan.FromSeconds(1));
        (await PublishAsync(sender, "doors", 0)).IsSuccess.ShouldBeTrue();
    }
}
