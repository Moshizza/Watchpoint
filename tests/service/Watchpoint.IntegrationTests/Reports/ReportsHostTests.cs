using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Shouldly;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Http;
using Xunit;

namespace Watchpoint.IntegrationTests.Reports;

/// <summary>A host with alarms and events in history on two devices, and users who see one, all or nothing (spec RPT §5).</summary>
public sealed class ReportsNodeFixture(PostgresContainerFixture postgres) : ApiNodeFixture(postgres)
{
    private const string Password = "Qv7#mK2!pL9@wZ4r";

    /// <summary>The device the partial user sees: 3 alarms and 5 events.</summary>
    internal Guid Seen { get; private set; }

    /// <summary>Another one: 4 alarms and 7 events.</summary>
    internal Guid Hidden { get; private set; }

    internal string Partial { get; private set; } = string.Empty;

    /// <summary>May run reports, but sees neither alarms nor events.</summary>
    internal string Runner { get; private set; } = string.Empty;

    /// <summary>Sees alarms, but may not run reports.</summary>
    internal string Operator { get; private set; } = string.Empty;

    protected override void Configure(Dictionary<string, JsonNode> sections)
    {
        var identity = (JsonObject)sections["Identity"];
        identity["SignInRatePerIp"] = 1000;
        identity["SignInRatePerLogin"] = 1000;
    }

    protected override async Task AfterReadyAsync(HttpClient admin, CancellationToken ct)
    {
        var devices = JsonNode.Parse(await admin.GetStringAsync("api/v1/devices?limit=2", ct))!["items"]!.AsArray();
        (Seen, Hidden) = (devices[0]!["id"]!.GetValue<Guid>(), devices[1]!["id"]!.GetValue<Guid>());

        // A rule that exists: the alarms of a deleted one are only for who sees everything (ALM §13).
        var rules = JsonNode.Parse(await admin.GetStringAsync("api/v1/alarm-rules", ct))!;
        var rule = (rules as JsonArray ?? rules["items"]!.AsArray())[0]!;
        await using (var connection = new NpgsqlConnection(ConnectionString))
        {
            await connection.OpenAsync(ct);
            await using var seed = new NpgsqlCommand("""
                INSERT INTO wp_history.alarms (time, id, rule_id, rule_key, rule_version, source_id, source_name, state, priority_initial, priority_final, count, last_occurrence_at, escalation_level)
                SELECT now() - interval '3 days', gen_random_uuid(), @rule, @key, 1, CASE WHEN n <= 3 THEN @seen ELSE @hidden END,
                       CASE WHEN n <= 3 THEN 'Seen door' ELSE 'Hidden door' END, 4, 50, 50, 1, now(), 0
                FROM generate_series(1, 7) n;
                INSERT INTO wp_history.events (time, id, seq, kind, category, severity, entity_id, origin_type, payload, title_key, title_args)
                SELECT now() - interval '3 days', gen_random_uuid(), n, 'report.kind', 0, 3, CASE WHEN n <= 5 THEN @seen ELSE @hidden END, 0, '{}', 'events.x.title', '{}'
                FROM generate_series(1, 12) n;
                """, connection);
            seed.Parameters.AddWithValue("seen", Seen);
            seed.Parameters.AddWithValue("hidden", Hidden);
            seed.Parameters.AddWithValue("rule", rule["id"]!.GetValue<Guid>());
            seed.Parameters.AddWithValue("key", rule["key"]!.GetValue<string>());
            await seed.ExecuteNonQueryAsync(ct);
        }

        object scope = new { devices = new[] { Seen } };
        object run = new { permission = "reports.run", scope = new { everything = true } };
        Partial = await UserAsync(admin, "report-partial", [run, new { permission = "alarms.view", scope }, new { permission = "operate.events.view", scope }], ct);
        Runner = await UserAsync(admin, "report-runner", [run], ct);
        Operator = await UserAsync(admin, "report-operator", [new { permission = "alarms.view", scope }], ct);
    }

    private async Task<string> UserAsync(HttpClient admin, string login, object[] grants, CancellationToken ct)
    {
        using var created = await admin.PostAsJsonAsync("api/v1/users", new { login, displayName = login, password = Password }, ct);
        var body = await created.Content.ReadAsStringAsync(ct);
        var id = JsonNode.Parse(body)!["id"]?.GetValue<Guid>() ?? throw new InvalidOperationException(body);
        using var put = await admin.PutVersionedAsync($"api/v1/users/{id}/grants", 0, new { grants }, ct);
        put.IsSuccessStatusCode.ShouldBeTrue(await put.Content.ReadAsStringAsync(ct));
        using var anonymous = Client();
        using var signed = await anonymous.PostAsJsonAsync("api/v1/auth/sign-in",
            new { login, password = Password, clientKind = "web", clientInstanceId = "report-" + Guid.NewGuid().ToString("N") }, ct);
        var tokens = JsonNode.Parse(await signed.Content.ReadAsStringAsync(ct))!;
        return tokens["accessToken"]?.GetValue<string>() ?? throw new InvalidOperationException(tokens.ToJsonString());
    }
}

/// <summary>Reports through a real host (spec RPT §5, §9).</summary>
[Trait("layer", "I")]
[Trait("spec", "RPT")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class ReportsHostTests(ReportsNodeFixture node) : IClassFixture<ReportsNodeFixture>
{
    private static readonly string[] _formats = ["html", "xlsx", "csv"];
    private static readonly string[] _pdf = ["pdf"];

    private const string Range = """{"relative":"previousDays:7"}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RPT_I_006_A_published_template_shows_each_person_only_what_they_may_see()
    {
        await PublishAsync("reports.template", "report", """
            {"key":"site.week","name":{"default":"The week"},"page":{},"parameters":[{"name":"range","kind":"timeRange","label":{"default":"Period"},"required":true}],"blocks":[
            {"type":"table","id":"alarms","data":{"source":"alarms.list","arguments":{"range":"{{param.range}}"}},"columns":[{"name":"source"}]},
            {"type":"kpi","id":"figures","items":[
              {"label":{"default":"Alarms"},"data":{"source":"alarms.stats","arguments":{"range":"{{param.range}}"}},"column":"raised"},
              {"label":{"default":"Events"},"data":{"source":"events.counts","arguments":{"range":"{{param.range}}","groupBy":"kind"}},"column":"count","aggregate":"max"}]}]}
            """);

        var (status, everything) = await PreviewAsync(node.AdminToken, "site.week");
        status.ShouldBe(HttpStatusCode.OK, everything);
        Count(everything, "Seen door").ShouldBe(3);
        Count(everything, "Hidden door").ShouldBe(4);
        everything.ShouldContain("<div class=\"value\">7</div>");
        everything.ShouldContain("<div class=\"value\">12</div>");

        (status, var part) = await PreviewAsync(node.Partial, "site.week");
        status.ShouldBe(HttpStatusCode.OK, part);
        Count(part, "Seen door").ShouldBe(3);
        part.ShouldNotContain("Hidden door");
        part.ShouldContain("<div class=\"value\">3</div>");
        part.ShouldContain("<div class=\"value\">5</div>");
        (await KeysAsync(node.Partial)).ShouldContain("site.week");

        // Without a right on the data there is no report, and it is not offered; without the right to run there is nothing.
        (await KeysAsync(node.Runner)).ShouldBe(["std.commandReport"]); // Everybody sees the own commands.
        (status, var refused) = await PreviewAsync(node.Runner, "site.week");
        (status, JsonNode.Parse(refused)!["code"]!.GetValue<string>()).ShouldBe((HttpStatusCode.Forbidden, "reports.datasource.forbidden"));
        (await PreviewAsync(node.Operator, "site.week")).Status.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task RPT_I_007_The_alarm_statistics_come_from_the_standard_template()
    {
        var (status, html) = await PreviewAsync(node.Partial, "std.alarmStatistics", "ar");
        status.ShouldBe(HttpStatusCode.OK, html);
        html.ShouldContain("dir=\"rtl\"");
        html.ShouldContain("<svg");
        html.ShouldContain("Seen door");
        html.ShouldNotContain("Hidden door");
    }

    [Fact]
    public async Task RPT_I_008_Every_standard_template_answers_and_the_ones_about_people_are_audited()
    {
        var keys = await KeysAsync(node.AdminToken);
        keys.Where(k => k.StartsWith("std.", StringComparison.Ordinal)).Count().ShouldBe(8);
        using var admin = node.Client(node.AdminToken);
        await PublishAsync("scheduling.calendar", "calendar", """
            {"key":"report-opening","name":{"default":"Opening hours"},"timeZone":"UTC","weekly":{"monday":[{"start":"08:00","end":"18:00"}]},"exceptions":[],"holidaySets":[]}
            """);
        foreach (var key in keys.Where(k => k.StartsWith("std.", StringComparison.Ordinal)))
        {
            var (status, html) = await PreviewAsync(node.AdminToken, key, more: key == "std.intrusionSummary" ? ("calendar", "report-opening") : null);
            status.ShouldBe(HttpStatusCode.OK, $"{key}: {html}");
            html.ShouldContain("</html>");
        }

        // The partial user has none of the sensitive ones, and of the others only those with rights on every source.
        (await KeysAsync(node.Partial)).Where(k => k.StartsWith("std.", StringComparison.Ordinal))
            .ShouldBe(["std.accessSummary", "std.alarmStatistics", "std.commandReport", "std.deviceAvailability", "std.intrusionSummary", "std.shiftReport"]);
        JsonArray? runs = null;
        await ApiNodeFixture.PollAsync(async () =>
        {
            var now = DateTimeOffset.UtcNow;
            runs = JsonNode.Parse(await admin.GetStringAsync($"api/v1/audit?action=reports.run&from={now.AddHours(-1):yyyy-MM-ddTHH:mm:ssZ}&to={now.AddHours(1):yyyy-MM-ddTHH:mm:ssZ}", Ct))!["items"]!.AsArray();
            return runs.Count >= 2;
        }, TimeSpan.FromSeconds(30), "the runs are in the audit trail", Ct);
        runs!.Select(r => r!["details"]!["template"]!.GetValue<string>()).Distinct().ShouldBe(["std.auditReport", "std.operatorPerformance"], ignoreOrder: true);
    }

    [Fact]
    public async Task RPT_I_009_The_files_of_a_run_are_for_its_reader_only()
    {
        using var partial = node.Client(node.Partial);
        using var started = await partial.PostAsJsonAsync("api/v1/reports/runs", new { template = "std.alarmStatistics", formats = _formats, parameters = new { range = JsonNode.Parse(Range) } }, Ct);
        started.StatusCode.ShouldBe(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync(Ct));
        var job = JsonNode.Parse(await started.Content.ReadAsStringAsync(Ct))!["jobId"]!.GetValue<Guid>();
        JsonNode? done = null;
        await ApiNodeFixture.PollAsync(async () => (done = JsonNode.Parse(await partial.GetStringAsync($"api/v1/jobs/{job}", Ct)))!["status"]!.GetValue<string>() != "running", TimeSpan.FromSeconds(60), "the report is made", Ct);
        done!["status"]!.GetValue<string>().ShouldBe("succeeded", done.ToJsonString());

        var id = done["result"]!["run"]!.GetValue<Guid>();
        var run = JsonNode.Parse(await partial.GetStringAsync($"api/v1/reports/runs/{id}", Ct))!;
        run["status"]!.GetValue<string>().ShouldBe("succeeded");
        var outputs = run["outputs"]!.AsArray();
        outputs.Select(o => o!["format"]!.GetValue<string>()).ShouldBe(_formats);
        JsonNode.Parse(await partial.GetStringAsync("api/v1/reports/runs", Ct))!["items"]!.AsArray().Select(r => r!["id"]!.GetValue<Guid>()).ShouldContain(id);

        // The page cannot run or load anything, wherever it is opened from.
        var file = $"api/v1/files/{outputs[0]!["fileId"]!.GetValue<Guid>()}/content";
        using (var html = await partial.GetAsync(file, Ct))
        {
            html.StatusCode.ShouldBe(HttpStatusCode.OK, await html.Content.ReadAsStringAsync(Ct));
            html.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("attachment");
            html.Headers.GetValues("Content-Security-Policy").Single().ShouldContain("sandbox");
            var text = await html.Content.ReadAsStringAsync(Ct);
            text.ShouldContain("Seen door");
            text.ShouldNotContain("Hidden door");
            text.ShouldContain("Alarms of deleted rules are not included.");
        }

        // Nobody else, not even an administrator, who sees that there was a run.
        using var admin = node.Client(node.AdminToken);
        using (var other = await admin.GetAsync(file, Ct))
        {
            other.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        JsonNode.Parse(await admin.GetStringAsync($"api/v1/reports/runs/{id}", Ct))!["outputs"]!.AsArray().ShouldBeEmpty();
        using var runner = node.Client(node.Runner);
        using (var hidden = await runner.GetAsync($"api/v1/reports/runs/{id}", Ct))
        {
            hidden.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        using var all = await runner.GetAsync("api/v1/reports/runs?all=true", Ct);
        all.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task RPT_I_010_A_node_without_a_browser_says_that_it_has_no_PDF()
    {
        using var partial = node.Client(node.Partial);
        var formats = JsonNode.Parse(await partial.GetStringAsync("api/v1/report-formats", Ct))!["items"]!.AsArray();
        formats.Select(f => (f!["format"]!.GetValue<string>(), f["available"]!.GetValue<bool>(), (string?)f["reason"])).ShouldBe([("html", true, null), ("xlsx", true, null), ("csv", true, null), ("pdf", false, "not_installed")]);
        using var refused = await partial.PostAsJsonAsync("api/v1/reports/runs", new { template = "std.alarmStatistics", formats = _pdf, parameters = new { range = JsonNode.Parse(Range) } }, Ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        JsonNode.Parse(await refused.Content.ReadAsStringAsync(Ct))!["code"]!.GetValue<string>().ShouldBe("reports.pdf.unavailable");
    }

    private static int Count(string html, string text) => html.Split($"<bdi>{text}</bdi>").Length - 1;

    private async Task<List<string>> KeysAsync(string token)
    {
        using var client = node.Client(token);
        return [.. JsonNode.Parse(await client.GetStringAsync("api/v1/report-templates", Ct))!["items"]!.AsArray().Select(t => t!["key"]!.GetValue<string>())];
    }

    private async Task<(HttpStatusCode Status, string Body)> PreviewAsync(string token, string template, string? culture = null, (string Name, string Value)? more = null)
    {
        using var client = node.Client(token);
        var parameters = new JsonObject { ["range"] = JsonNode.Parse(Range) };
        if (more is { } extra)
        {
            parameters[extra.Name] = extra.Value;
        }

        using var response = await client.PostAsJsonAsync("api/v1/reports/preview", new { template, culture, parameters }, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        return (response.StatusCode, response.IsSuccessStatusCode ? JsonNode.Parse(body)!["html"]!.GetValue<string>() : body);
    }

    private async Task PublishAsync(string type, string name, string content)
    {
        using var admin = node.Client(node.AdminToken);
        using var created = await admin.PostAsJsonAsync("api/v1/drafts", new { name }, Ct);
        var draft = JsonNode.Parse(await created.Content.ReadAsStringAsync(Ct))!["id"]!.GetValue<Guid>();
        var tag = await SendAsync(HttpMethod.Put, $"api/v1/drafts/{draft}/entries", created.Headers.ETag!.Tag,
            new { @ref = new { type, id = Guid.CreateVersion7() }, operation = "create", content = JsonNode.Parse(content) });
        await SendAsync(HttpMethod.Post, $"api/v1/drafts/{draft}/publish", tag, new { comment = "a report" });

        async Task<string> SendAsync(HttpMethod method, string url, string etag, object body)
        {
            using var request = new HttpRequestMessage(method, url) { Content = JsonContent.Create(body) };
            request.Headers.TryAddWithoutValidation("If-Match", etag);
            using var response = await admin.SendAsync(request, Ct);
            response.IsSuccessStatusCode.ShouldBeTrue(await response.Content.ReadAsStringAsync(Ct));
            return response.Headers.ETag?.Tag ?? string.Empty;
        }
    }
}
