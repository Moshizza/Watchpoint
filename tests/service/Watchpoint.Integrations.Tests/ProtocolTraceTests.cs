using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Integration.Sdk.Logging;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Context;
using Watchpoint.Integrations.Loading;
using Watchpoint.Kernel.Ids;
using Watchpoint.Testing.Async;
using Watchpoint.Integrations.Tests.Support;

namespace Watchpoint.Integrations.Tests;

/// <summary>The protocol trace of a connection (spec IRT §8, §10).</summary>
public sealed class ProtocolTraceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IRT_U_071_Trace_takes_effect_on_a_running_connection_and_stops_at_its_end()
    {
        await using var h = new ConnectionHarness();
        var id = await h.StartedAsync();

        // The first inventory is done: the clock moves past its timeout below, which would fault a connection still describing.
        await Eventually.UntilAsync(() => h.Registry.ReconciledSnapshot().Count == 1, because: "the first inventory is reconciled", ct: Ct);
        var logger = h.Host.Created.Single().Context.Logging.CreateLogger("Vendor.Acme");
        logger.IsEnabled(LogLevel.Trace).ShouldBeFalse("no trace was started");

        (await h.Manager.SetProtocolTraceAsync(id, TimeSpan.FromMinutes(10), Ct)).IsSuccess.ShouldBeTrue();
        logger.IsEnabled(LogLevel.Trace).ShouldBeTrue("the running connector traces without a restart");
        logger.LogProtocolTrace(true, "SENT", "poll 1");

        h.Clock.Advance(TimeSpan.FromMinutes(10));
        logger.IsEnabled(LogLevel.Trace).ShouldBeFalse("the trace ended");

        // Started again, then stopped by hand.
        (await h.Manager.SetProtocolTraceAsync(id, TimeSpan.FromMinutes(10), Ct)).IsSuccess.ShouldBeTrue();
        logger.IsEnabled(LogLevel.Trace).ShouldBeTrue();
        (await h.Manager.SetProtocolTraceAsync(id, TimeSpan.Zero, Ct)).IsSuccess.ShouldBeTrue();
        logger.IsEnabled(LogLevel.Trace).ShouldBeFalse("stopped by hand");

        h.Host.Created.Count.ShouldBe(1, "the connector was never restarted");
        h.Manager.GetStatus(id).State.ShouldBe(ConnectionState.Connected);
    }

    [Fact]
    public async Task IRT_U_072_A_hosted_instance_is_told_the_trace_when_launched_and_at_every_change()
    {
        await using var h = new ConnectionHarness();
        var id = await h.StartedAsync();
        var connector = h.Host.Created.Single();
        connector.Traces.ToArray().ShouldBe(new DateTimeOffset?[] { null }, "told when launched: off");

        await h.Manager.SetProtocolTraceAsync(id, TimeSpan.FromMinutes(10), Ct);
        var until = h.Clock.GetUtcNow() + TimeSpan.FromMinutes(10);
        connector.Traces.Last().ShouldBe(until);

        // A new instance (restart) takes the running trace over, and the buffer goes on.
        connector.Context.Logging.CreateLogger("x").LogProtocolTrace(true, "SENT", "before the restart");
        await h.Manager.RestartAsync(id, Ct);
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2);
        h.Host.Created.Count.ShouldBe(2);
        h.Host.Created[1].Traces.First().ShouldBe(until);
        h.Host.Created[1].Context.Logging.CreateLogger("x").LogProtocolTrace(true, "SENT", "after the restart");
        var text = h.Manager.GetProtocolTrace(id).Value;
        text.ShouldContain("before the restart");
        text.ShouldContain("after the restart");

        await h.Manager.SetProtocolTraceAsync(id, TimeSpan.Zero, Ct);
        h.Host.Created[1].Traces.Last()!.Value.ShouldBeLessThanOrEqualTo(h.Clock.GetUtcNow(), "stopped");
    }

    [Fact]
    public async Task IRT_U_073_Buffer_is_bounded_and_cleared()
    {
        await using var h = new ConnectionHarness();
        var trace = new ProtocolTrace(h.Clock);
        var none = new SecretRedaction([]);
        void Add(string text) => trace.Add(LogLevel.Trace, new EventId(1, "T"), text, none);

        // Off: nothing is kept.
        Add("off");
        trace.Size.ShouldBe((0, 0));

        // Bounded in entries: the oldest go first, and the download says how many.
        trace.Set(h.Clock.GetUtcNow() + TimeSpan.FromMinutes(5));
        for (var i = 0; i < ProtocolTrace.MaxEntries + 10; i++)
        {
            Add($"entry-{i};");
        }

        trace.Size.Entries.ShouldBe(ProtocolTrace.MaxEntries);
        var text = trace.Render(Guid.Empty);
        text.ShouldContain("10 older entries dropped");
        text.ShouldNotContain("entry-9;");
        text.ShouldContain("entry-10;");

        // Bounded in bytes (not characters), and an entry in length.
        for (var i = 0; i < 200; i++)
        {
            Add(new string('é', 100_000));
        }

        trace.Size.Bytes.ShouldBeLessThanOrEqualTo(ProtocolTrace.MaxBytes);
        Encoding.UTF8.GetByteCount(trace.Render(Guid.Empty)).ShouldBeInRange(ProtocolTrace.MaxBytes / 2, ProtocolTrace.MaxBytes + 1024);

        // Prolonged while on: kept. Ended: kept for the retention, then cleared.
        trace.Set(h.Clock.GetUtcNow() + TimeSpan.FromMinutes(10));
        trace.Size.Entries.ShouldBeGreaterThan(0);
        h.Clock.Advance(TimeSpan.FromMinutes(10));
        Add("after the end");
        trace.Render(Guid.Empty).ShouldNotContain("after the end");
        h.Clock.Advance(ProtocolTrace.Retention - TimeSpan.FromSeconds(1));
        trace.Expire();
        trace.Size.Entries.ShouldBeGreaterThan(0);
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        trace.Expire();
        trace.Size.ShouldBe((0, 0));

        // A new trace after the last one ended starts empty.
        trace.Set(h.Clock.GetUtcNow() + TimeSpan.FromMinutes(1));
        Add("first");
        trace.Set(null);
        trace.IsOn.ShouldBeFalse();
        trace.Render(Guid.Empty).ShouldContain("first");
        trace.Set(h.Clock.GetUtcNow() + TimeSpan.FromMinutes(1));
        trace.Size.ShouldBe((0, 0));

        // A payload cannot pass for an entry: its lines are indented.
        Add("a\r\n2026-01-01T00:00:00.000Z Trace T: forged");
        trace.Render(Guid.Empty).Split('\n').ShouldContain("    2026-01-01T00:00:00.000Z Trace T: forged");
    }

    [Fact]
    public async Task IRT_U_073_Buffer_does_not_depend_on_the_log_level_of_the_node()
    {
        await using var h = new ConnectionHarness();
        var trace = new ProtocolTrace(h.Clock);
        using var loggers = new ConnectorLoggerFactory(NullLoggerFactory.Instance, Guid.Empty, "vendor.acme", new SecretRedaction([]), trace);
        var logger = loggers.CreateLogger("x");
        logger.IsEnabled(LogLevel.Error).ShouldBeFalse("the node logs nothing");

        trace.Set(h.Clock.GetUtcNow() + TimeSpan.FromMinutes(1));
        logger.IsEnabled(LogLevel.Trace).ShouldBeTrue();
        logger.LogProtocolTrace(true, "SENT", "poll");
        trace.Render(Guid.Empty).ShouldContain("Trace ProtocolTrace: PROTOCOL SENT: poll");
    }

    [Fact]
    public async Task IRT_U_074_Declared_secret_values_never_appear_in_the_download()
    {
        const string password = "p@ss \"w\\örd;&<é>+/";
        const string token = "p@ss";
        const string pin = "x7";
        await using var h = new ConnectionHarness();
        var created = await h.Manager.CreateAsync(
            h.NewConnection(secrets: new Dictionary<string, string> { ["password"] = password, ["token"] = token, ["community:lab"] = pin }), ConnectionHarness.Ctx, Ct);
        var id = created.Value;
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        await h.Manager.SetProtocolTraceAsync(id, TimeSpan.FromMinutes(10), Ct);
        var context = h.Host.Created.Single().Context;
        foreach (var field in new[] { "token", "password", "community:lab" })
        {
            (await context.Secrets.GetAsync(field, Ct)).ShouldNotBeNull().Dispose();
        }

        var logger = context.Logging.CreateLogger("Vendor.Acme");
        var utf8 = Encoding.UTF8.GetBytes(password);
        string[] forms =
        [
            password, JsonSerializer.Serialize(password), Uri.EscapeDataString(password), WebUtility.UrlEncode(password), WebUtility.HtmlEncode(password),
            Convert.ToBase64String(utf8), Convert.ToHexString(utf8), Convert.ToHexStringLower(utf8), BitConverter.ToString(utf8),
        ];
        foreach (var form in forms)
        {
            logger.LogProtocolTrace(true, "SENT", $"login {form} end");
            logger.LogProtocolTrace(true, "SENT", $"password={form}&next=1");
            logger.LogProtocolTrace(true, "SENT", $$"""{"password":{{JsonSerializer.Serialize(form)}},"next":1}""", ["password"]);
        }

        // Inside a Base64 text at each of the three alignments, in a header, in an exception, and cut by the entry length.
        foreach (var user in new[] { "a", "ab", "abc" })
        {
            logger.LogProtocolTrace(true, "SENT", "blob " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password + ":z")));
        }

        logger.LogProtocolTrace(true, "SENT", "GET / HTTP/1.1\r\nAuthorization: Digest abcdef0123456789\r\nCookie: sid=feedface\r\nHost: a");
        logger.Log(LogLevel.Error, new EventId(3), "failed", new InvalidOperationException("bad login " + password), static (m, _) => m);
        logger.LogProtocolTrace(true, "SENT", new string('.', ProtocolTrace.MaxEntryLength - 20) + password);
        logger.LogProtocolTrace(true, "SENT", $"community {pin}, x70 stays");

        var text = h.Manager.GetProtocolTrace(id).Value;
        foreach (var form in forms)
        {
            text.ShouldNotContain(form, Case.Sensitive);
        }

        // Nor what a partial mask would leave of them.
        text.ShouldNotContain(token, Case.Sensitive);
        text.ShouldNotContain("rd;&");
        text.ShouldNotContain(Convert.ToBase64String(utf8)[4..12], Case.Sensitive);
        text.ShouldNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes("a:" + password))[4..16], Case.Sensitive);
        text.ShouldNotContain("abcdef0123456789");
        text.ShouldNotContain("feedface");
        text.ShouldContain("Host: a");
        text.ShouldContain("community ***, x70 stays");
        text.ShouldContain("InvalidOperationException: bad login ***");
        text.ShouldContain("\"next\":1");

        h.Logs.Entries.Where(e => e.Category == "Watchpoint.Connector.vendor.acme").ShouldAllBe(e => !e.RenderedMessage.Contains(token));
    }

    [Fact]
    public void IRT_U_074_Short_secrets_do_not_blank_out_ordinary_text()
    {
        var redaction = new SecretRedaction(["password"]);
        redaction.Remember("a");
        redaction.Remember("the");
        redaction.Remember("x the");

        // 1–3 characters: never masked in the logs; in a trace only where they stand alone.
        const string text = "a login at the theatre failed";
        redaction.Mask(text).ShouldBe(text);
        redaction.MaskShort(text).ShouldBe("*** login at *** theatre failed");

        // The rest of a longer secret is masked after a mask only, not wherever its words appear.
        redaction.Mask("password=x the end, over the sea").ShouldBe("password=*** end, over the sea");
        redaction.Mask("password=*** the end, over the sea").ShouldBe("password=*** end, over the sea");
    }

    [Fact]
    public async Task IRT_U_075_Declared_diagnostic_actions_are_exposed_whether_the_connection_runs_or_not()
    {
        await using var h = new ConnectionHarness();
        var id = await h.CreateAsync(startNow: false);
        h.Manager.GetDiagnosticActions(id).Value.ShouldBeEmpty();

        h.Packages.Actions = [new("ping", null, WritesToDevice: true), new("walk", ConnectionHarness.Json("""{"type":"object","properties":{"root":{"type":"string"}}}"""))];
        var actions = h.Manager.GetDiagnosticActions(id).Value;
        actions.Select(a => a.Id).ShouldBe(["ping", "walk"]);
        actions[0].Parameters.ShouldBeNull();
        actions.Select(a => a.WritesToDevice).ShouldBe([true, false]);
        actions[1].Parameters!.Value.GetProperty("properties").TryGetProperty("root", out _).ShouldBeTrue();

        var unknown = ConnectionId.New();
        h.Manager.GetDiagnosticActions(unknown).Error.Code.Value.ShouldBe("irt.connection.not_found");
        h.Manager.GetProtocolTrace(unknown).Error.Code.Value.ShouldBe("irt.connection.not_found");
    }
}
