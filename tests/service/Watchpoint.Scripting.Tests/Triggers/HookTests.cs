using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Automations.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Hooks;
using Watchpoint.Scripting.Internal.Storage;
using Watchpoint.Scripting.Tests.Gateway;
using Watchpoint.Scripting.Tests.NodeSide;
using Watchpoint.Secrets.Contracts;
using Xunit;

namespace Watchpoint.Scripting.Tests.Triggers;

/// <summary>The webhooks of scripts (SCR §8 <i>Webhooks</i>).</summary>
[Trait("layer", "U")]
[Trait("spec", "SCR")]
public sealed class HookTests : IAsyncDisposable
{
    private const string Secret = "a secret of the hook";
    private const string Body = """{"count":3}""";

    private readonly TriggerHarness _h = new();
    private readonly HookHost _host = new();
    private readonly NotedCalls _calls = new();
    private readonly Nodes _nodes = new();
    private readonly Row _store = new();
    private readonly Guard _guard = new();
    private readonly VirtualTests.AuditList _audit = new();
    private readonly FakeLogger<ScriptHooks> _log = new();
    private readonly HookRuns _runs;
    private readonly ScriptHooks _hooks;

    public HookTests()
    {
        var secrets = new HookSecrets(_h.Site.Vault);
        _runs = new HookRuns(_h.Table, _host, _calls, secrets, _nodes, _h.Site.Time, new FakeLogger<HookRuns>());
        _hooks = new ScriptHooks(_store, secrets, _runs, _nodes, _guard, _guard, _guard, _h.Site.Time, _log, _audit);
    }

    public async ValueTask DisposeAsync()
    {
        await _hooks.DisposeAsync();
        _h.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ScriptDocument Script(params (string Name, object Options)[] hooks)
    {
        var id = Guid.NewGuid();
        var script = new ScriptDocument(id, "occupancy", 1, "main.js", []) { Identity = _h.Site.Robot };
        Register(script, hooks);
        _store.Records.Add(new ScriptRecord { Id = id, Key = script.Key, Version = 1, Document = JsonSerializer.Serialize(new { key = script.Key, enabled = true, identity = _h.Site.Robot.Value }) });
        foreach (var (name, _) in hooks)
        {
            _h.Site.Vault.Put(new SecretOwner("Scripting.Hooks", id), Secret, "script-hook/" + name);
        }

        return script;
    }

    private void Register(ScriptDocument script, params (string Name, object Options)[] hooks) =>
        _h.Table.Set(script, [.. hooks.Select((h, i) => JsonSerializer.Serialize(new { id = "h" + i, kind = "webhook", args = new[] { h.Name, h.Options } }))]);

    private string Sign(string body, string? id = null, string secret = Secret, TimeSpan ahead = default)
    {
        var t = (_h.Site.Time.GetUtcNow() + ahead).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var mac = Convert.ToHexStringLower(HookSignature.Sign(Encoding.UTF8.GetBytes(secret), t, id, Encoding.UTF8.GetBytes(body)));
        return id is null ? $"t={t},v1={mac}" : $"t={t},id={id},v1={mac}";
    }

    private Task<HookAnswer> SendAsync(string? header, string body = Body, string hook = "count", string key = "occupancy") => _hooks.TakeAsync(key, hook, header, Encoding.UTF8.GetBytes(body), Ct);

    [Fact]
    public async Task SCR_U_173_A_signed_request_starts_the_handler_and_gets_its_answer()
    {
        Script(("count", new { }));
        _host.Answer = """{"status":201,"body":{"taken":true}}""";

        var answer = await SendAsync(Sign(Body, "evt-1"));

        (answer.Status, answer.Body, answer.Code).ShouldBe((201, """{"taken":true}""", null));
        var started = _host.Started.ShouldHaveSingleItem();
        (started.HandlerId, started.Depth).ShouldBe(("h0", 1), "another system is outside of every chain");
        started.Payload.ShouldBe("""{"id":"evt-1","time":"2026-12-24T12:00:00.000Z","body":{"count":3}}""");
    }

    [Theory]
    [InlineData("null", 204, null)]
    [InlineData("""{"status":204,"body":1}""", 204, null)]
    [InlineData("""{"status":422,"body":null}""", 422, null)]
    [InlineData("""{"status":302}""", 500, ScriptErrors.HookAnswerInvalid)]
    [InlineData("""{"status":"200"}""", 500, ScriptErrors.HookAnswerInvalid)]
    [InlineData("""{"status":101}""", 500, ScriptErrors.HookAnswerInvalid)]
    [InlineData("7", 500, ScriptErrors.HookAnswerInvalid)]
    public async Task SCR_U_174_What_a_handler_may_answer(string returned, int status, string? code)
    {
        Script(("count", new { }));
        _host.Answer = returned;
        var answer = await SendAsync(Sign(Body));
        (answer.Status, answer.Code).ShouldBe((status, code));
    }

    [Fact]
    public async Task SCR_U_175_Whoever_cannot_sign_learns_nothing()
    {
        var script = Script(("count", new { }), ("open", new { }));
        var late = Sign(Body, ahead: -HookSignature.Tolerance - TimeSpan.FromSeconds(1));
        foreach (var answer in new[]
        {
            await SendAsync(null), await SendAsync("t=1,v1=zz"), await SendAsync(Sign(Body, secret: "other")), await SendAsync(Sign(Body), body: """{"count":4}"""), await SendAsync(late),
            await SendAsync(Sign(Body), hook: "other"), await SendAsync(Sign(Body), hook: "No Name"), await SendAsync(Sign(Body), key: "nobody"),
        })
        {
            answer.ShouldBe(HookAnswer.Refused(401, "common.unauthenticated"));
        }

        // Nor when the script is off, or is gone from the node that runs the scripts and the request never reached it.
        _store.Records[0].Document = JsonSerializer.Serialize(new { key = "occupancy", enabled = false });
        (await SendAsync(Sign(Body))).Status.ShouldBe(401);
        _host.Started.ShouldBeEmpty();
        _nodes.Asked.ShouldBe(0, "nothing unsigned goes to another node");
        _calls.Known.ShouldBeEmpty();

        // The log says why, once a minute.
        var told = _log.Entries.Count;
        await SendAsync(Sign(Body, secret: "other"), key: script.Key);
        _log.Entries.Count.ShouldBe(told);
    }

    [Fact]
    public async Task SCR_U_176_The_same_request_starts_the_handler_once()
    {
        Script(("count", new { }));
        _host.Waiting = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = SendAsync(Sign(Body, "evt-1"));
        (await SendAsync(Sign("""{"count":9}""", "evt-1"), """{"count":9}""")).ShouldBe(HookAnswer.Refused(409, ScriptErrors.HookRunning));
        _host.Waiting.SetResult("""{"status":200,"body":1}""");
        (await first).Status.ShouldBe(200);
        _host.Waiting = null;

        // Sent again, also signed anew, it gets the same answer; without an id the same signed bytes are the same request.
        (await SendAsync(Sign(Body, "evt-1", ahead: TimeSpan.FromSeconds(1)))).ShouldBe(await first);
        var unnamed = Sign(Body);
        await SendAsync(unnamed);
        await SendAsync(unnamed);
        _host.Started.Count.ShouldBe(2);

        // For as long as the signature is fresh, also when the clock of the sender is ahead.
        var ahead = Sign(Body, ahead: TimeSpan.FromMinutes(4));
        await SendAsync(ahead);
        _h.Site.Time.Advance(TimeSpan.FromMinutes(8));
        await SendAsync(ahead);
        _host.Started.Count.ShouldBe(3);
        (await SendAsync(Sign(Body, "evt-1"))).Status.ShouldBe(204);
        _host.Started.Count.ShouldBe(4, "after five minutes the id is a new request");

        // Signed anew while it is known, it is known for as long as the new signature is fresh.
        _h.Site.Time.Advance(TimeSpan.FromMinutes(4));
        var anew = Sign(Body, "evt-1");
        await SendAsync(anew);
        _h.Site.Time.Advance(TimeSpan.FromMinutes(4));
        await SendAsync(anew);
        _host.Started.Count.ShouldBe(4);
    }

    [Fact]
    public async Task SCR_U_177_A_handler_that_takes_too_long_or_fails()
    {
        Script(("count", new { }));
        _host.Waiting = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var header = Sign(Body, "slow");
        var slow = SendAsync(header);
        _h.Site.Time.Advance(HookRuns.RunsFor);
        (await slow).ShouldBe(HookAnswer.Refused(504, ScriptErrors.HookTimeout));
        _host.Waiting.SetResult("null");
        _host.Waiting = null;
        (await SendAsync(header)).ShouldBe(await slow, "it ran: the same request does not start it again");

        _host.Error = (ScriptInvocationOutcome.Failed, Error.Internal("the text of the script") with { Code = ErrorCode.FromTrusted(ScriptErrors.ScriptError) });
        (await SendAsync(Sign(Body, "fails"))).ShouldBe(HookAnswer.Refused(500, ScriptErrors.ScriptError));

        // One that did not start can come again.
        _host.Error = (ScriptInvocationOutcome.Refused, Error.Unavailable(ScriptErrors.LimitQueue));
        (await SendAsync(Sign(Body, "full"))).ShouldBe(HookAnswer.Refused(503, ScriptErrors.LimitQueue));
        _host.Error = null;
        (await SendAsync(Sign(Body, "full"))).Status.ShouldBe(204);
        _host.Started.Count.ShouldBe(4);

        // The script host ended: nobody knows how far the handler got, so the same request does not start it again.
        _host.Error = (ScriptInvocationOutcome.Refused, Error.Unavailable(ScriptErrors.HostUnavailable));
        (await SendAsync(Sign(Body, "ended"))).ShouldBe(HookAnswer.Refused(503, ScriptErrors.HostUnavailable));
        _host.Error = null;
        (await SendAsync(Sign(Body, "ended"))).ShouldBe(HookAnswer.Refused(503, ScriptErrors.HostUnavailable));
        _host.Started.Count.ShouldBe(5);

        // Without the note nothing starts.
        _calls.Broken = true;
        (await SendAsync(Sign(Body, "noted"))).ShouldBe(HookAnswer.Refused(503, "common.unavailable"));
        _host.Started.Count.ShouldBe(5);
    }

    [Fact]
    public async Task SCR_U_178_Too_many_requests_and_bodies_that_do_not_fit_start_nothing()
    {
        Script(("count", new { schema = new { type = "object", required = Many("count"), properties = new { count = new { type = "integer", minimum = 0 } }, additionalProperties = false } }), ("other", new { }));
        foreach (var (body, path) in new[] { ("[1]", ""), ("no", ""), ("7", ""), ("{}", ""), ("""{"count":-1}""", "/count") })
        {
            var refused = await SendAsync(Sign(body), body);
            (refused.Status, refused.Code, refused.Wrong!.Keys.ShouldHaveSingleItem()).ShouldBe((400, "common.validation.failed", path));
        }

        for (var i = 5; i < HookRuns.PerMinute; i++)
        {
            (await SendAsync(Sign(Body, "e" + i))).Status.ShouldBe(204);
        }

        (await SendAsync(Sign(Body, "more"))).Status.ShouldBe(429);
        (await SendAsync(Sign(Body, "more"), hook: "other")).Status.ShouldBe(204, "each webhook has its own");
        _host.Started.Count.ShouldBe(HookRuns.PerMinute - 5 + 1);
    }

    [Theory]
    [InlineData("""{"pattern":"^(a+)+$"}""", "/pattern")]
    [InlineData("""{"properties":{"a":{"$ref":"#"}}}""", "/properties/a/$ref")]
    [InlineData("""{"items":{"items":7}}""", "/items/items")]
    [InlineData("""{"type":["string","text"]}""", "/type")]
    [InlineData("""{"maxLength":-1}""", "/maxLength")]
    [InlineData("""{"anyOf":[{}]}""", "/anyOf")]
    [InlineData("""{"enum":[1,{}]}""", "/enum")]
    public void SCR_U_179_A_schema_has_only_the_keywords_that_take_no_time(string schema, string path)
    {
        using var json = JsonDocument.Parse(schema);
        HookSchema.Read(json.RootElement, out var wrong).ShouldBeNull();
        wrong.ShouldBe(path + ": common.value.not_allowed");

        // The webhook never starts, and the log says so.
        Script(("count", new { schema = json.RootElement }), ("good", new { }), ("good", new { }));
        _h.Table.Current.Of("webhook", "count").ShouldBeEmpty();
        _h.Table.Current.Of("webhook", "good").ShouldHaveSingleItem().Handler.ShouldBe("h1");
        _h.TableLog.Entries.Count.ShouldBe(2);
    }

    [Fact]
    public void SCR_U_182_A_schema_is_checked_as_the_standard_says()
    {
        // The library for JSON Schema says the same of every pair; the places are ours.
        string[] schemas =
        [
            "{}", """{"type":"integer"}""", """{"type":["number","null"]}""", """{"enum":[1,"1",true,null,2.50]}""", """{"minimum":1,"maximum":2.5}""", """{"minLength":1,"maxLength":2}""",
            """{"minItems":1,"maxItems":2,"items":{"type":"string"}}""", """{"required":["a"],"properties":{"a":{"type":"integer"},"b":{"items":{"required":["c"]}}}}""",
            """{"type":"object","properties":{"a":{}},"additionalProperties":false}""", """{"items":{"items":{"enum":["x"]}}}""", """{"type":"array","minimum":3}""",
        ];
        string[] bodies =
        [
            "null", "true", "0", "1", "1.0", "-1", "2.5", "2.50", "3", "1e2", "\"\"", "\"1\"", "\"x\"", "\"\\ud83d\\ude00\\ud83d\\ude00\"", "\"abc\"", "[]", "[1]", """["x","y"]""", """["x","y","z"]""", """[["x"],["y"]]""",
            "{}", """{"a":1}""", """{"a":"1"}""", """{"a":1,"b":[{"c":1},{}]}""", """{"b":[]}""", """{"a":null,"z":1}""",
        ];
        foreach (var schema in schemas)
        {
            using var parsed = JsonDocument.Parse(schema);
            var ours = HookSchema.Read(parsed.RootElement, out _).ShouldNotBeNull();
            var standard = Json.Schema.JsonSchema.FromText(schema, new Json.Schema.BuildOptions { SchemaRegistry = new Json.Schema.SchemaRegistry() });
            foreach (var body in bodies)
            {
                using var value = JsonDocument.Parse(body);
                (ours.Check(value.RootElement).Count == 0).ShouldBe(standard.Evaluate(value.RootElement).IsValid, $"{schema} {body}");
            }
        }

        string[] Places(string schema, string body)
        {
            using var parsed = JsonDocument.Parse(schema);
            using var value = JsonDocument.Parse(body);
            return [.. HookSchema.Read(parsed.RootElement, out _)!.Check(value.RootElement).Select(w => $"{w.Path} {w.Code.Value}")];
        }

        Places("""{"properties":{"a/b":{"items":{"properties":{"c":{"maximum":1}}}}}}""", """{"a/b":[{"c":1},{"c":2}]}""").ShouldBe(["/a~1b/1/c common.value.out_of_range"]);
        Places("""{"additionalProperties":false}""", "{" + string.Join(',', Enumerable.Range(0, 50).Select(i => $"\"m{i}\":1")) + "}").Length.ShouldBe(10);
        // Numbers that the library does not take.
        Places("""{"items":{"minimum":-1,"maximum":1,"type":"number"}}""", "[1e300,-1e300,1e-400]").ShouldBe(["/0 common.value.out_of_range", "/1 common.value.out_of_range"]);
        Places("""{"items":{"type":"integer"}}""", "[1e300,1e-20]").ShouldBe(["/1 common.value.invalid_format"]);
        Places("""{"maxLength":5}""", "\"\\ud800\"").ShouldBe([" common.value.invalid_format"], "half a character is no text");
    }

    [Fact]
    public void SCR_U_183_The_lists_of_a_schema_do_not_make_a_body_dearer()
    {
        // Many values in the schema, and a body full of what fits none of them: it ends after ten, and what fits is looked up.
        string Values(int count) => $$$"""{"items":{"enum":[{{{string.Join(',', Enumerable.Range(0, count))}}}]}}""";
        using var allowed = JsonDocument.Parse(Values(HookSchema.MaxValues));
        using var tooMany = JsonDocument.Parse(Values(HookSchema.MaxValues + 1));
        HookSchema.Read(tooMany.RootElement, out var wrong).ShouldBeNull();
        wrong.ShouldBe("/items/enum: common.value.not_allowed");
        using var body = JsonDocument.Parse($"[{string.Join(',', Enumerable.Repeat("-1", 1_000))}]");
        HookSchema.Read(allowed.RootElement, out _)!.Check(body.RootElement).Count.ShouldBe(10);

        // Deeper than a body can be: told in the log, and the other handlers of the script run.
        var deep = string.Concat(Enumerable.Repeat("""{"items":""", 70)) + "{}" + new string('}', 70);
        _h.Table.Set(new ScriptDocument(Guid.NewGuid(), "deep", 1, "main.js", []), [$$"""{"id":"h0","kind":"webhook","args":["deep",{"schema":{{deep}}}]}""", """{"id":"h1","kind":"webhook","args":["good",{}]}"""]);
        _h.Table.Current.Of("webhook", "deep").ShouldBeEmpty();
        _h.Table.Current.Of("webhook", "good").ShouldHaveSingleItem();
        _h.TableLog.Entries.ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("webhook", """["bad",{"schema":{"enum":["\ud800"]}}]""")]
    [InlineData("webhook", """["bad",{"schema":{"required":["\ud800"]}}]""")]
    [InlineData("webhook", """["bad",{"schema":{"properties":{"\ud800":{}}}}]""")]
    [InlineData("webhook", """["bad",{"schema":{"type":"\ud800"}}]""")]
    [InlineData("webhook", """["bad",{"schema":{"\ud800":1}}]""")]
    [InlineData("webhook", """["\ud800",{}]""")]
    [InlineData("message", """["\ud800"]""")]
    [InlineData("event", """[{"path":"\ud800"}]""")]
    [InlineData("property", """[{"property":"a.b","device":"\ud800"}]""")]
    public void SCR_U_184_Half_a_character_ends_the_handler_that_has_it_and_no_other(string kind, string arguments)
    {
        // A script can write one: JSON.stringify makes an escape of it, and there is no such text.
        _h.Table.Set(new ScriptDocument(Guid.NewGuid(), "half", 1, "main.js", []),
            [$$"""{"id":"h0","kind":"{{kind}}","args":{{arguments}}}""", """{"id":"h1","kind":"webhook","args":["good",{}]}"""]);
        _h.Table.Current.Of("webhook", "good").ShouldHaveSingleItem().Handler.ShouldBe("h1");
        _h.Table.Current.Of("webhook", "bad").ShouldBeEmpty();
        _h.TableLog.Entries.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task SCR_U_180_The_node_that_runs_the_scripts_looks_at_the_signature_itself()
    {
        var script = Script(("count", new { }));
        var question = new HookQuestion(script.ScriptId, "count", Sign(Body, secret: "other"), Encoding.UTF8.GetBytes(Body));
        (await _runs.AnswerAsync(question)).Status.ShouldBe(401);
        _host.Started.ShouldBeEmpty();

        // A node that does not run them asks it. Nobody there: nothing is lost, the sender tries again.
        using var elsewhere = new TriggerHarness();
        var secrets = new HookSecrets(_h.Site.Vault);
        await using var other = new ScriptHooks(_store, secrets, new HookRuns(elsewhere.Table, _host, _calls, secrets, _nodes, _h.Site.Time, new FakeLogger<HookRuns>()), _nodes, _guard, _guard, _guard, _h.Site.Time, _log);
        (await other.TakeAsync("occupancy", "count", Sign(Body), Encoding.UTF8.GetBytes(Body), Ct)).ShouldBe(HookAnswer.Refused(503, ScriptErrors.HostUnavailable));
        _nodes.Runs = _runs;
        (await other.TakeAsync("occupancy", "count", Sign(Body), Encoding.UTF8.GetBytes(Body), Ct)).Status.ShouldBe(204);
        _host.Started.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task SCR_U_181_The_secret_is_made_by_who_may_publish_the_script_and_goes_with_the_webhook()
    {
        var script = Script(("count", new { }));
        _h.Site.Vault.Secrets.Clear();
        (await SendAsync(Sign(Body))).Status.ShouldBe(401);

        async Task<string> RefusedAsync(string hook = "count", Guid? of = null) => (await _hooks.MakeSecretAsync(of ?? script.ScriptId, hook, "proof", _guard, Ct)).Error.Code.Value;
        _guard.Refusal = new DelegationRefusal(PermissionCode.FromTrusted("alarms.raise.script"), "permission");
        (await RefusedAsync()).ShouldBe(ScriptErrors.IdentityDelegation);
        _guard.Refusal = null;
        (await RefusedAsync("other")).ShouldBe(ScriptErrors.HookNotRegistered);
        (await RefusedAsync(of: Guid.NewGuid())).ShouldBe("common.not_found");
        _guard.Proven = false;
        (await RefusedAsync()).ShouldBe("identity.stepup.required");
        _h.Site.Vault.Secrets.ShouldBeEmpty();
        _audit.Records.ShouldBeEmpty();

        _guard.Proven = true;
        var (path, old) = (await _hooks.MakeSecretAsync(script.ScriptId, "count", "proof", _guard, Ct)).Value;
        path.ShouldBe("/api/v1/scripts/hooks/occupancy/count");
        (await SendAsync(Sign(Body, secret: old))).Status.ShouldBe(204);
        var current = (await _hooks.MakeSecretAsync(script.ScriptId, "count", "proof", _guard, Ct)).Value.Secret;
        (await SendAsync(Sign(Body, "a", old))).Status.ShouldBe(401);
        (await SendAsync(Sign(Body, "a", current))).Status.ShouldBe(204);
        await NodeHarness.UntilAsync(() => _audit.Records.Count == 2);
        _audit.Records.ShouldAllBe(r => r.Action.Value == "scripts.hookSecretMade" && r.Severity == AuditSeverity.Sensitive && !r.Details!.Value.GetRawText().Contains(old) && !r.Details!.Value.GetRawText().Contains(current));

        // The secret is made: neither an audit that is away nor a caller that goes takes the answer away, and the entry is written later.
        _audit.Fault = new InvalidOperationException("The audit is away.");
        using var gone = new CancellationTokenSource();
        _guard.OnProof = gone.Cancel;
        current = (await _hooks.MakeSecretAsync(script.ScriptId, "count", "proof", _guard, gone.Token)).Value.Secret;
        (await SendAsync(Sign(Body, "b", current))).Status.ShouldBe(204);
        await NodeHarness.UntilAsync(() => _audit.Refused > 0);
        _audit.Fault = null;
        await NodeHarness.UntilAsync(() =>
        {
            _h.Site.Time.Advance(TimeSpan.FromSeconds(1));
            return _audit.Records.Count == 3;
        });

        // A slip in the schema does not end the secret: the webhook is still in the code.
        Register(script, ("count", new { schema = new { pattern = "x" } }));
        _h.Table.Hooks.ShouldHaveSingleItem().Value.ShouldBe(["count"]);
        Register(script, ("count", new { }));

        // A version that runs without the webhook ends its secret; what is over is deleted without a request.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var looking = _runs.RunAsync(stop.Token);
        _h.Site.Vault.Secrets.ShouldHaveSingleItem();
        _calls.Known.Count.ShouldBe(3);
        _h.Site.Time.Advance(TimeSpan.FromMinutes(6));
        await NodeHarness.UntilAsync(() => _calls.Known.IsEmpty);
        Register(script, ("another", new { }));
        await NodeHarness.UntilAsync(() => _h.Site.Vault.Secrets.IsEmpty);
        await stop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(looking);
        _nodes.Listening.ShouldBeFalse();
    }

    private static string[] Many(params string[] values) => values;

    private sealed class HookHost : IScriptHost
    {
        public Watchpoint.Integrations.Hosting.Contracts.HostState State => default;

        public ConcurrentQueue<ScriptInvocation> Started { get; } = new();

        public string Answer { get; set; } = "null";

        public TaskCompletionSource<string>? Waiting { get; set; }

        public (ScriptInvocationOutcome Outcome, Error Error)? Error { get; set; }

        public async Task<ScriptInvocationResult> InvokeAsync(ScriptInvocation invocation, CancellationToken ct)
        {
            Started.Enqueue(invocation);
            var error = Error;
            var answer = Waiting is { } waiting ? await waiting.Task : Answer;
            return new ScriptInvocationResult(error?.Outcome ?? ScriptInvocationOutcome.Succeeded, answer, error?.Error, 1, default, default);
        }

        public ScriptRuntimeState? GetState(Guid scriptId) => new(scriptId, 1, true, false, 0, 0);

        public Task<Result<ScriptDeployment>> DeployAsync(ScriptDocument script, CancellationToken ct) => throw new NotSupportedException();

        public Task UndeployAsync(Guid scriptId, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> ResumeAsync(Guid scriptId, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class NotedCalls : IHookCalls
    {
        public ConcurrentDictionary<HookCall, (DateTimeOffset Until, HookAnswer? Answer)> Known { get; } = new();

        public bool Broken { get; set; }

        public Task<(bool IsNew, HookAnswer? Kept)> TakeAsync(HookCall call, DateTimeOffset now, DateTimeOffset until, CancellationToken ct)
        {
            if (Broken)
            {
                throw new InvalidOperationException("The database is away.");
            }

            var isNew = !Known.TryGetValue(call, out var known) || known.Until < now;
            Known[call] = isNew ? (until, null) : (until > known.Until ? until : known.Until, known.Answer);

            return Task.FromResult((isNew, isNew ? null : known.Answer));
        }

        public Task KeepAsync(HookCall call, HookAnswer answer, CancellationToken ct)
        {
            Known[call] = (Known[call].Until, answer);
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(HookCall call, CancellationToken ct) => Task.FromResult(Known.TryRemove(call, out _));

        public Task TidyAsync(DateTimeOffset now, CancellationToken ct)
        {
            foreach (var old in Known.Where(k => k.Value.Until < now))
            {
                Known.TryRemove(old.Key, out _);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class Nodes : INodeCalls
    {
        public HookRuns? Runs { get; set; }

        public int Asked { get; private set; }

        public bool Listening { get; private set; }

        public async Task<Result<byte[]>> CallAsync(string topic, Guid key, ReadOnlyMemory<byte> request, TimeSpan timeout, CancellationToken ct)
        {
            Asked++;
            return Runs is null ? Error.Unavailable("pipeline.operation.not_taken") : JsonSerializer.SerializeToUtf8Bytes(await Runs.AnswerAsync(JsonSerializer.Deserialize<HookQuestion>(request.Span)!));
        }

        public Task<IAsyncDisposable> ListenAsync(string topic, Guid key, Func<ReadOnlyMemory<byte>, Task<byte[]>> handler, CancellationToken ct)
        {
            Listening = true;
            return Task.FromResult<IAsyncDisposable>(new Ending(() => Listening = false));
        }

        private sealed class Ending(Action end) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                end();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class Row : IScriptStore
    {
        public List<ScriptRecord> Records { get; } = [];

        public Task<IReadOnlyList<ScriptRecord>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ScriptRecord>>(Records);

        public Task<ScriptRecord?> FindAsync(Guid id, CancellationToken ct) => Task.FromResult(Records.Find(r => r.Id == id));

        public Task<ScriptRecord?> FindByKeyAsync(string key, CancellationToken ct) => Task.FromResult(Records.Find(r => r.Key == key));

        public Task<bool> HasKeyAsync(string key, IReadOnlyCollection<Guid> except, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<EndpointRecord>> ListEndpointsAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task WriteAsync(ScriptWrite write, System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>The administrator, and what is asked about them.</summary>
    private sealed class Guard : IRightsDelegation, IStepUpProofs, IUserNames, ICurrentUser
    {
        public DelegationRefusal? Refusal { get; set; }

        public bool Proven { get; set; } = true;

        public Action? OnProof { get; set; }

        public bool IsAuthenticated => true;

        public UserId UserId { get; } = UserId.New();

        public SessionId SessionId { get; } = SessionId.New();

        public ClientKind ClientKind => ClientKind.Desktop;

        public bool IsAdministrator => true;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => throw new NotSupportedException();

        public ValueTask<Api.Contracts.IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) => throw new NotSupportedException();

        public DelegationRefusal? Check(UserId actor, UserId identity) => Refusal;

        public Result Consume(string? token, SessionId session, DateTimeOffset now)
        {
            OnProof?.Invoke();
            return Proven && token == "proof" ? Result.Success() : Result.Failure(Error.Create(ErrorKind.Forbidden, "identity.stepup.required"));
        }

        public string? NameOf(UserId? id) => "Admin";
    }
}
