using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Configuration;
using Watchpoint.Automations.Internal.Control;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Automations.Tests;

/// <summary>Automations started by other systems (spec AUT §6, trigger <c>webhook</c>).</summary>
public sealed class HookTests : IDisposable
{
    private readonly EngineSite _s = new();
    private readonly Caller _alice;

    public HookTests() => _alice = new Caller(_s.Harness.Users.Add("Alice", UserKind.Person), SessionId.New(), ClientKind.Web);

    public void Dispose() => _s.Dispose();

    private Task<AutomationId> PublishAsync(Action<JsonObject>? change = null, AutomationId? replaces = null) => _s.PublishAsync(d =>
    {
        d["trigger"] = JsonNode.Parse("""{"kind":"webhook","parameters":[{"name":"door","type":"string","required":true},{"name":"minutes","type":"int"}]}""");
        d["nodes"] = JsonNode.Parse("""[ { "id": "done", "type": "end", "message": "{{trigger.request}}" } ]""");
        d["edges"] = new JsonArray();
        change?.Invoke(d);
    }, "hook", replaces);

    private async Task<string> SecretAsync(EngineNode node, AutomationId id)
    {
        _s.Proofs.Fresh.Add("proof");
        return (await node.Hooks(_s).MakeSecretAsync(id, "proof", _alice, Harness.Ct)).Value;
    }

    /// <summary>What a sender puts in the header.</summary>
    private string Sign(string secret, string body, string? id = null, TimeSpan? ago = null)
    {
        var t = (_s.Harness.Time.GetUtcNow() - (ago ?? TimeSpan.Zero)).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var mac = Convert.ToHexStringLower(HookSignature.Sign(Encoding.UTF8.GetBytes(secret), t, id, Encoding.UTF8.GetBytes(body)));
        return id is null ? $"t={t},v1={mac}" : $"t={t},id={id},v1={mac}";
    }

    private static async Task<string> SendAsync(AutomationHooks hooks, AutomationId id, string? header, string body) =>
        await hooks.TakeAsync(id, header, Encoding.UTF8.GetBytes(body), Harness.Ct) is { IsSuccess: false } refused ? refused.Error.Code.Value : "accepted";

    private List<StartRequestedBody> Asked() => _s.Bodies<StartRequestedBody>(AutomationRecords.StartRequested);

    [Fact]
    public void AUT_U_166_A_signature_has_one_form_and_an_id_is_signed_too()
    {
        // Worked out with another tool: printf '1766750400.{"a":1}' | openssl dgst -sha256 -hmac secret
        const string mac = "1eedd29d3820be207f34aa467510dd8fb06099311a4d7434cd9e24f74f2d4aa1";
        const string withId = "830da93eac65722346c6511424782c583dcaaf1d4e32b9821985ebef43722167";
        var body = """{"a":1}"""u8.ToArray();
        HookSignature.Parse($"t=1766750400,v1={mac}")!.Matches("secret"u8, body).ShouldBeTrue();
        HookSignature.Parse($"t=1766750400, v1={mac.ToUpperInvariant()}")!.Matches("secret"u8, body).ShouldBeTrue();
        HookSignature.Parse($"t=1766750400,id=evt-1,v1={withId}")!.Matches("secret"u8, body).ShouldBeTrue();

        HookSignature.Parse($"t=1766750400,v1={mac}")!.Matches("other"u8, body).ShouldBeFalse();
        HookSignature.Parse($"t=1766750401,v1={mac}")!.Matches("secret"u8, body).ShouldBeFalse();
        HookSignature.Parse($"t=1766750400,v1={mac}")!.Matches("secret"u8, """{"a":2}"""u8).ShouldBeFalse();
        HookSignature.Parse($"t=1766750400,id=evt-1,v1={mac}")!.Matches("secret"u8, body).ShouldBeFalse("the id is signed");
        HookSignature.Parse($"t=1766750400,v1={withId}")!.Matches("secret"u8, body).ShouldBeFalse("and cannot be left out");

        foreach (var wrong in new[]
        {
            null, string.Empty, "x", "t=1766750400", $"v1={mac}", $"t=-1,v1={mac}", $"t=1e9,v1={mac}", $"t=999999999999,v1={mac}", "t=1766750400,v1=abcd", $"t=1766750400,v1={mac}00",
            $"t=1766750400,t=1766750400,v1={mac}", $"t=1766750400,id=a.b,v1={mac}", $"t=1766750400,id=,v1={mac}", $"t=1766750400,id={new string('a', 65)},v1={mac}", $"t=1766750400,v2=1,v1={mac}",
            new string('t', 400),
        })
        {
            HookSignature.Parse(wrong).ShouldBeNull(wrong);
        }
    }

    [Fact]
    public async Task AUT_U_167_A_signed_request_starts_once_on_any_node_and_an_event_with_an_id_whenever_it_comes_again()
    {
        var id = await PublishAsync();
        await using var node = await EngineNode.CreateAsync(_s);
        await using var other = await EngineNode.CreateAsync(_s);
        node.WriteHistoryWithLease();
        var secret = await SecretAsync(node, id);
        const string body = """{"door":"main","minutes":3,"vendor":{"noise":[1,2]},"door2":null}""";
        var header = Sign(secret, body);
        (await SendAsync(other.Hooks(_s), id, header, body)).ShouldBe("accepted");
        (await SendAsync(other.Hooks(_s), id, header, body)).ShouldBe("accepted");
        (await SendAsync(node.Hooks(_s), id, header, body)).ShouldBe("accepted");
        var start = Asked().ShouldHaveSingleItem();
        start.Trigger.Where(t => t.Key != "time").ToDictionary(t => t.Key, t => t.Value).ShouldBe(new Dictionary<string, WpValue>
        {
            ["parameters.door"] = WpValue.String("main"),
            ["parameters.minutes"] = WpValue.Int(3),
            ["request"] = WpValue.String(string.Empty),
        }, ignoreOrder: true);
        await _s.UntilAsync(() => _s.History.Runs.Values.Any(r => r.FinishedAt is not null), "it ran");
        _s.History.Runs.Values.Single().Kind.ShouldBe("webhook");

        // The same content a second later is another event, as far as anybody can tell; with an id the sender says so.
        await _s.PassAsync(TimeSpan.FromSeconds(1));
        (await SendAsync(node.Hooks(_s), id, Sign(secret, body), body)).ShouldBe("accepted");
        Asked().Count.ShouldBe(2);
        (await SendAsync(node.Hooks(_s), id, Sign(secret, body, "evt-1"), body)).ShouldBe("accepted");
        (await SendAsync(node.Hooks(_s), id, Sign(secret, body, "evt-2"), body)).ShouldBe("accepted");
        Asked().Count.ShouldBe(4, "two events in one second");
        await _s.UntilAsync(() => _s.History.Runs.Values.Count(r => r.FinishedAt is not null) == 4, "all ran");
        await _s.PassAsync(TimeSpan.FromMinutes(40), TimeSpan.FromSeconds(30));
        (await SendAsync(node.Hooks(_s), id, Sign(secret, body, "evt-1"), body)).ShouldBe("accepted");
        Asked().Count.ShouldBe(4, "the sender tries again much later: the list of runs still knows it");
    }

    [Fact]
    public async Task AUT_U_168_Who_cannot_sign_learns_nothing_and_the_log_says_why()
    {
        var id = await PublishAsync();
        var manual = await _s.PublishAsync(d =>
        {
            d["trigger"] = JsonNode.Parse("""{"kind":"manual"}""");
            d["nodes"] = JsonNode.Parse("""[ { "id": "done", "type": "end" } ]""");
            d["edges"] = new JsonArray();
        }, "manual");
        await using var node = await EngineNode.CreateAsync(_s);
        var hooks = node.Hooks(_s);
        const string body = """{"door":"main"}""";
        List<string> reasons = [];
        async Task RefusedAsync(string reason, AutomationId automation, string? header)
        {
            (await SendAsync(hooks, automation, header, body)).ShouldBe("common.unauthenticated", reason);
            reasons.Add(reason);
            node.Logs.WithEventId(2919).Select(l => l.Properties["Reason"]).ShouldBe(reasons);
        }

        await RefusedAsync("no secret was made", id, Sign("x", body));
        var secret = await SecretAsync(node, id);
        await RefusedAsync("wrong signature", id, Sign("x", body));
        await RefusedAsync("no signature of the right form", id, "sha256=abc");
        await RefusedAsync("signed too long ago, or the clocks differ", id, Sign(secret, body, ago: TimeSpan.FromMinutes(6)));
        await RefusedAsync("no automation with a webhook", AutomationId.New(), Sign(secret, body));
        (await SendAsync(hooks, id, Sign(secret, body, ago: TimeSpan.FromMinutes(-6)), body)).ShouldBe("common.unauthenticated");
        (await SendAsync(hooks, manual, Sign(secret, body), body)).ShouldBe("common.unauthenticated");
        (await SendAsync(hooks, id, Sign(secret, body, ago: TimeSpan.FromMinutes(4)), body)).ShouldBe("accepted");

        // Another secret: the first one counts no more.
        var second = await SecretAsync(node, id);
        second.ShouldNotBe(secret);
        _s.Vault.Secrets.Count.ShouldBe(1);
        (await SendAsync(hooks, id, Sign(secret, body), body)).ShouldBe("common.unauthenticated");
        (await SendAsync(hooks, id, Sign(second, body), body)).ShouldBe("accepted");
        await PublishAsync(d => d["enabled"] = false, id);
        await node.ReloadAsync();
        (await SendAsync(hooks, id, Sign(second, body), body)).ShouldBe("common.unauthenticated");
        node.Logs.WithEventId(2919).Last().Properties["Reason"].ShouldBe("the automation is off");
        Asked().Count.ShouldBe(2);
    }

    [Fact]
    public async Task AUT_U_169_What_is_signed_is_checked_and_counted_and_nobody_else_uses_up_the_count()
    {
        var id = await PublishAsync();
        await using var node = await EngineNode.CreateAsync(_s);
        var hooks = node.Hooks(_s);
        var secret = await SecretAsync(node, id);
        async Task<List<string>> ErrorsAsync(string body) =>
            [.. (await hooks.TakeAsync(id, Sign(secret, body), Encoding.UTF8.GetBytes(body), Harness.Ct)).Error.FieldErrors.Select(e => $"{e.Code.Value} {e.Path}")];
        (await ErrorsAsync("""{"minutes":3}""")).ShouldBe(["common.value.required /door"]);
        (await ErrorsAsync("""{"door":"main","minutes":"3"}""")).ShouldBe(["common.value.invalid_format /minutes"]);
        (await ErrorsAsync("""["door"]""")).ShouldBe(["common.value.invalid_format "]);
        (await ErrorsAsync("door=main")).ShouldBe(["common.value.invalid_format "]);
        (await ErrorsAsync($$"""{"door":"{{new string('x', 1001)}}"}""")).ShouldHaveSingleItem().ShouldEndWith(" /door");
        Asked().ShouldBeEmpty();

        for (var i = 0; i < 100; i++)
        {
            (await SendAsync(hooks, id, Sign("wrong", "{}"), "{}")).ShouldBe("common.unauthenticated");
        }

        for (var i = 5; i < AutomationHooks.MaxPerMinute; i++)
        {
            var body = $$"""{"door":"{{i}}"}""";
            (await SendAsync(hooks, id, Sign(secret, body), body)).ShouldBe("accepted");
        }

        (await SendAsync(hooks, id, Sign(secret, """{"door":"one more"}"""), """{"door":"one more"}""")).ShouldBe("common.rate_limited");
        await _s.PassAsync(TimeSpan.FromSeconds(61));
        (await SendAsync(hooks, id, Sign(secret, """{"door":"one more"}"""), """{"door":"one more"}""")).ShouldBe("accepted");
    }

    [Fact]
    public async Task AUT_U_170_A_secret_needs_the_right_to_start_and_a_proof_and_goes_with_its_automation()
    {
        var id = await PublishAsync(d => d["location"] = _s.Harness.BuildingA.Value.ToString());
        await using var node = await EngineNode.CreateAsync(_s);
        var hooks = node.Hooks(_s);
        async Task<string> MakeAsync(AutomationId automation, string? proof) =>
            await hooks.MakeSecretAsync(automation, proof, _alice, Harness.Ct) is { IsSuccess: false } refused ? refused.Error.Code.Value : "made";
        (await MakeAsync(id, null)).ShouldBe("identity.stepup.required");
        (await MakeAsync(AutomationId.New(), "proof")).ShouldBe(AutomationErrors.AutomationNotFound);
        _s.Proofs.Fresh.Add("proof");
        foreach (var permission in new[] { AutomationPermissions.Run, AutomationPermissions.ConfigEdit })
        {
            _s.Harness.Rights.Places[(_alice.User, permission)] = [_s.Harness.BuildingB];
            (await MakeAsync(id, "proof")).ShouldBe("common.forbidden");
            _s.Harness.Rights.Places.Clear();
        }

        var called = await PublishAsync(d =>
        {
            (d["key"], d["trigger"]) = ("auto-called", JsonNode.Parse("""{"kind":"called"}"""));
            d["nodes"] = JsonNode.Parse("""[ { "id": "done", "type": "end" } ]""");
        });
        await node.ReloadAsync();
        (await MakeAsync(called, "proof")).ShouldBe(AutomationErrors.HookNotWebhook);
        _s.Vault.Secrets.ShouldBeEmpty();
        (await MakeAsync(id, "proof")).ShouldBe("made");
        var audit = _s.Audit.Records.ShouldHaveSingleItem();
        (audit.Action.Value, audit.Objects.Single().Id, audit.Details).ShouldBe(("automations.hookSecretMade", id.Value, null));

        // The automation is deleted, and its secret with it.
        var applier = new AutomationApplier(_s.Harness.Store, _s.Harness.Uses, _s.Harness.Calendars, _s.Harness.Catalog, _s.Harness.Time, hooks);
        await applier.CompleteApplyAsync([new AppliedEntry(new ConfigObjectRef(AutomationDocuments.Type, called.Value), EntryOperation.Delete, 0, null, null)], Context(), Harness.Ct);
        _s.Vault.Secrets.Count.ShouldBe(1);
        await applier.CompleteApplyAsync([new AppliedEntry(new ConfigObjectRef(AutomationDocuments.Type, id.Value), EntryOperation.Delete, 0, null, null)], Context(), Harness.Ct);
        _s.Vault.Secrets.ShouldBeEmpty();
    }

    private ConfigApplyContext Context() => new(_alice.User, ChangeSetId.New(), 1, null);
}
