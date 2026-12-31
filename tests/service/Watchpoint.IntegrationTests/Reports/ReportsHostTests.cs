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

    /// <summary>Sees the alarms of one device and may have own schedules.</summary>
    internal string Scheduler { get; private set; } = string.Empty;

    /// <summary>The export folder of the settings that is there; the one named Gone is not.</summary>
    internal DirectoryInfo Archive => new(Path.Combine(DataDirectory, "archive"));

    /// <summary>Sees alarms, but may not run reports.</summary>
    internal string Operator { get; private set; } = string.Empty;

    protected override void Configure(Dictionary<string, JsonNode> sections)
    {
        var identity = (JsonObject)sections["Identity"];
        identity["SignInRatePerIp"] = 1000;
        identity["SignInRatePerLogin"] = 1000;
        Archive.Create();
        sections["Reports"] = new JsonObject { ["Export"] = new JsonObject { ["Folders"] = new JsonObject { [nameof(Archive)] = Archive.FullName, ["Gone"] = Path.Combine(Archive.FullName, "gone") } } };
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
        Partial = await UserAsync(this, admin, "report-partial", [run, new { permission = "alarms.view", scope }, new { permission = "operate.events.view", scope }, new { permission = "operate.history.view", scope }], ct);
        Runner = await UserAsync(this, admin, "report-runner", [run], ct);
        Scheduler = await UserAsync(this, admin, "report-scheduler", [run, new { permission = "reports.schedule", scope = new { everything = true } }, new { permission = "alarms.view", scope }], ct);
        Operator = await UserAsync(this, admin, "report-operator", [new { permission = "alarms.view", scope }], ct);
    }

    internal static async Task<string> UserAsync(ApiNodeFixture node, HttpClient admin, string login, object[] grants, CancellationToken ct, string? email = null)
    {
        using var created = await admin.PostAsJsonAsync("api/v1/users", new { login, displayName = login, password = Password, email }, ct);
        var body = await created.Content.ReadAsStringAsync(ct);
        var id = JsonNode.Parse(body)!["id"]?.GetValue<Guid>() ?? throw new InvalidOperationException(body);
        using var put = await admin.PutVersionedAsync($"api/v1/users/{id}/grants", 0, new { grants }, ct);
        put.IsSuccessStatusCode.ShouldBeTrue(await put.Content.ReadAsStringAsync(ct));
        using var anonymous = node.Client();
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
public sealed partial class ReportsHostTests(ReportsNodeFixture node) : IClassFixture<ReportsNodeFixture>
{
    private static readonly string[] _formats = ["html", "xlsx", "csv"];
    private static readonly string[] _pdf = ["pdf"];
    private static readonly string[] _html = ["html"];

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
    public async Task RPT_I_012_The_values_of_a_property_are_shown_for_the_devices_whose_history_one_may_see()
    {
        await using (var connection = new NpgsqlConnection(node.ConnectionString))
        {
            await connection.OpenAsync(Ct);

            // Two days ago, which the numbers per hour hold, and now, which only the values hold.
            await using var seed = new NpgsqlCommand("""
                INSERT INTO wp_history.property_changes (time, device_id, path, v_num, quality, record_id)
                SELECT v.at, d.id, 'climate.temperature', v.value + d.more, 0, gen_random_uuid()
                FROM (VALUES (now() - interval '2 days', 10.25), (now() - interval '1 minute', 30.5)) v(at, value), (VALUES (@seen, 0), (@hidden, 1000)) d(id, more)
                """, connection);
            seed.Parameters.AddWithValue("seen", node.Seen);
            seed.Parameters.AddWithValue("hidden", node.Hidden);
            await seed.ExecuteNonQueryAsync(Ct);
            await ApiNodeFixture.PollAsync(async () =>
            {
                await using var there = new NpgsqlCommand("SELECT to_regclass('wp_history.property_hourly') IS NOT NULL", connection);
                return await there.ExecuteScalarAsync(Ct) is true;
            }, TimeSpan.FromSeconds(30), "the numbers per hour exist", Ct);
            await using var refresh = new NpgsqlCommand("CALL refresh_continuous_aggregate('wp_history.property_hourly', NULL, now() - interval '1 day')", connection);
            await ApiNodeFixture.PollAsync(async () =>
            {
                try
                {
                    await refresh.ExecuteNonQueryAsync(Ct);
                    return true;
                }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
                {
                    // The policy of the running host refreshes it at this moment, and TimescaleDB refuses a second one next to it.
                    return false;
                }
            }, TimeSpan.FromSeconds(30), "the numbers per hour are refreshed", Ct);
        }

        await PublishAsync("reports.template", "temperatures", """
            {"key":"site.temperatures","name":{"default":"Temperatures"},"page":{},"parameters":[{"name":"range","kind":"timeRange","label":{"default":"Period"},"required":true}],"blocks":[
            {"type":"kpi","id":"warmest","items":[{"label":{"default":"Warmest"},"data":DATA,"column":"largest","aggregate":"max"},{"label":{"default":"Coldest"},"data":DATA,"column":"smallest","aggregate":"min"}]}]}
            """.Replace("DATA", $$$"""{"source":"property.series","arguments":{"range":"{{param.range}}","devices":["{{{node.Seen}}}","{{{node.Hidden}}}"],"property":"climate.temperature","period":"day"}}""", StringComparison.Ordinal));
        var untilNow = $$"""{"from":"{{DateTimeOffset.UtcNow.AddDays(-5):O}}","to":"{{DateTimeOffset.UtcNow:O}}"}""";
        const string Missing = "Some of the chosen devices are not included.";
        var (status, all) = await PreviewAsync(node.AdminToken, "site.temperatures", range: untilNow);
        status.ShouldBe(HttpStatusCode.OK, all);
        all.ShouldContain("<div class=\"value\">1,030.5</div>");
        all.ShouldNotContain(Missing);

        (status, var part) = await PreviewAsync(node.Partial, "site.temperatures", range: untilNow);
        status.ShouldBe(HttpStatusCode.OK, part);
        part.ShouldContain("<div class=\"value\">30.5</div>");
        part.ShouldContain("<div class=\"value\">10.25</div>");
        part.ShouldContain(Missing);
        (await PreviewAsync(node.Runner, "site.temperatures")).Status.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("api/v1/report-people?text=report-partial", "report-partial")]
    [InlineData("api/v1/report-people/groups?text=night", "Night shift")]
    public async Task RPT_I_013_Names_of_persons_and_groups_need_the_right_for_reports_about_them(string url, string name)
    {
        using var admin = node.Client(node.AdminToken);
        if (url.Contains("groups", StringComparison.Ordinal))
        {
            using var created = await admin.PostAsJsonAsync("api/v1/user-groups", new { name = "Night shift" }, Ct);
            created.IsSuccessStatusCode.ShouldBeTrue(await created.Content.ReadAsStringAsync(Ct));
        }

        var item = JsonNode.Parse(await admin.GetStringAsync(url, Ct))!["items"]!.AsArray().ShouldHaveSingleItem()!.AsObject();
        item["name"]!.GetValue<string>().ShouldBe(name);
        item.Select(m => m.Key).ShouldBe(["id", "name"], ignoreOrder: true);
        using var partial = node.Client(node.Partial);
        using var refused = await partial.GetAsync(url, Ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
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

    [Fact]
    public async Task RPT_I_011_A_schedule_through_a_real_host_makes_a_report_for_each_recipient()
    {
        var shift = Guid.CreateVersion7();
        await PublishAsync("scheduling.calendar", "calendar", """
            {"key":"report-shift","name":{"default":"Shift"},"timeZone":"UTC","weekly":{"monday":[{"start":"08:00","end":"18:00"}]},"exceptions":[],"holidaySets":[]}
            """, shift);
        using var admin = node.Client(node.AdminToken);
        using var scheduler = node.Client(node.Scheduler);
        var me = JsonNode.Parse(await scheduler.GetStringAsync("api/v1/auth/me", Ct))!["user"]!["id"]!.GetValue<Guid>();
        var adminId = JsonNode.Parse(await admin.GetStringAsync("api/v1/auth/me", Ct))!["user"]!["id"]!.GetValue<Guid>();
        object Body(params Guid[] recipients) => new
        {
            name = "Every week", template = "std.alarmStatistics", formats = _html, recipients, trigger = new { type = "calendar", calendar = "report-shift", edge = "end" },
            parameters = new { range = JsonNode.Parse(Range) },
        };

        // For oneself; for others only who manages all schedules.
        using (var forbidden = await scheduler.PostAsJsonAsync("api/v1/report-schedules", Body(me, adminId), Ct))
        {
            forbidden.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }

        using (var own = await scheduler.PostAsJsonAsync("api/v1/report-schedules", Body(me), Ct))
        {
            own.StatusCode.ShouldBe(HttpStatusCode.Created, await own.Content.ReadAsStringAsync(Ct));
        }

        using var created = await admin.PostAsJsonAsync("api/v1/report-schedules", Body(me, adminId), Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var schedule = JsonNode.Parse(await created.Content.ReadAsStringAsync(Ct))!;
        var url = $"api/v1/report-schedules/{schedule["id"]!.GetValue<Guid>()}";
        var next = schedule["nextRunAt"]!.GetValue<DateTimeOffset>();
        (next.DayOfWeek, next.UtcDateTime.TimeOfDay).ShouldBe((DayOfWeek.Monday, TimeSpan.FromHours(18)));
        (await scheduler.GetAsync(url, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // Who manages all schedules chooses people by name; nobody else gets the list. Everybody can choose a calendar.
        (await scheduler.GetAsync("api/v1/report-schedules/recipients", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        JsonNode.Parse(await admin.GetStringAsync("api/v1/report-schedules/recipients?text=REPORT-SCHED&limit=5", Ct))!["items"]!.AsArray().ShouldHaveSingleItem()!["id"]!.GetValue<Guid>().ShouldBe(me);
        JsonNode.Parse(await admin.GetStringAsync($"api/v1/report-schedules/recipients?id={me}&id={adminId}", Ct))!["items"]!.AsArray().Count.ShouldBe(2);
        JsonNode.Parse(await scheduler.GetStringAsync("api/v1/report-calendars", Ct))!["items"]!.AsArray().Select(c => c!["key"]!.GetValue<string>()).ShouldContain("report-shift");

        // SCH knows it: a new trigger is stored at once.
        await using (var connection = new NpgsqlConnection(node.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await using var known = new NpgsqlCommand("SELECT count(*) FROM wp_scheduling.trigger_state WHERE owner = 'reports' AND key = @key", connection);
            known.Parameters.AddWithValue("key", schedule["id"]!.GetValue<Guid>().ToString("N"));
            await ApiNodeFixture.PollAsync(async () => (long)(await known.ExecuteScalarAsync(Ct))! == 1, TimeSpan.FromSeconds(20), "the trigger is registered", Ct);
        }

        using var started = await admin.PostAsync(url + "/run-now", null, Ct);
        started.StatusCode.ShouldBe(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync(Ct));
        JsonArray? runs = null;
        await ApiNodeFixture.PollAsync(async () => (runs = JsonNode.Parse(await admin.GetStringAsync(url + "/runs", Ct))!["items"]!.AsArray()).All(r => r!["finishedAt"] is not null) && runs.Count == 2,
            TimeSpan.FromSeconds(60), "both reports are made", Ct);
        runs!.Select(r => r!["status"]!.GetValue<string>()).ShouldAllBe(s => s == "succeeded", runs!.ToJsonString());

        // Each has only what they may see, and sees it in their own runs.
        runs!.Single(r => r!["reader"]!.GetValue<Guid>() == me)!["outputs"]!.AsArray().ShouldBeEmpty();
        var mine = JsonNode.Parse(await scheduler.GetStringAsync("api/v1/reports/runs", Ct))!["items"]!.AsArray().ShouldHaveSingleItem()!;
        var html = await scheduler.GetStringAsync($"api/v1/files/{mine["outputs"]![0]!["fileId"]!.GetValue<Guid>()}/content", Ct);
        html.ShouldContain("Seen door");
        html.ShouldNotContain("Hidden door");

        // Its calendar stays.
        (await PublishAsync("scheduling.calendar", "calendar", null, shift, refused: true)).ShouldContain("scheduling.calendar.in_use");
        using var deleted = await admin.DeleteAsync(url, Ct);
        deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task RPT_I_004_A_scheduled_report_goes_out_by_e_mail()
    {
        await using var mailpit = await MailpitContainer.StartAsync(null, Ct);
        using var admin = node.Client(node.AdminToken);
        async Task<JsonNode> PostAsync(HttpClient client, string path, object body)
        {
            using var response = await client.PostAsJsonAsync("api/v1/" + path, body, Ct);
            var answer = await response.Content.ReadAsStringAsync(Ct);
            response.IsSuccessStatusCode.ShouldBeTrue(path + ": " + answer);
            return answer.Length > 0 ? JsonNode.Parse(answer)! : new JsonObject();
        }

        async Task<JsonObject> MailAsync(string address, string subject)
        {
            JsonNode? found = null;
            await ApiNodeFixture.PollAsync(async () => (found = (await mailpit.MessagesAsync(Ct)).FirstOrDefault(m => m!["To"]![0]!["Address"]!.GetValue<string>() == address
                && m["Subject"]!.GetValue<string>().Contains(subject, StringComparison.Ordinal))) is not null, TimeSpan.FromSeconds(90), $"'{subject}' reaches {address}", Ct);
            return await mailpit.MessageAsync(found!["ID"]!.GetValue<string>(), Ct);
        }

        await PostAsync(admin, "notification-channels", new
        {
            document = new { instanceId = "email-default", kind = "email", email = new { host = mailpit.Host, port = mailpit.SmtpPort, from = "reports@watchpoint.test", security = "none", allowInsecure = true } },
        });
        var contact = (await PostAsync(admin, "notification-contacts", new { name = "Insurer", email = "insurer@site.test", language = "fr" }))["id"]!;
        var contactId = contact is JsonObject wrapped ? wrapped["value"]!.GetValue<Guid>() : contact.GetValue<Guid>();

        // A user with a confirmed address, who sees one device.
        object scope = new { devices = new[] { node.Seen } };
        var token = await ReportsNodeFixture.UserAsync(node, admin, "report-mail", [new { permission = "reports.run", scope = new { everything = true } }, new { permission = "alarms.view", scope }], Ct, "mail@site.test");
        using var user = node.Client(token);
        await PostAsync(user, "me/contact-verification", new { channel = "email" });
        var code = System.Text.RegularExpressions.Regex.Match((await MailAsync("mail@site.test", ""))["Text"]!.GetValue<string>(), @"\b[0-9]{6}\b").Value;
        await PostAsync(user, "me/contact-verification/confirm", new { channel = "email", code });
        var userId = JsonNode.Parse(await user.GetStringAsync("api/v1/auth/me", Ct))!["user"]!["id"]!.GetValue<Guid>();

        var schedule = await PostAsync(admin, "report-schedules", new
        {
            name = "Daily alarms", template = "std.alarmStatistics", formats = _formats, recipients = new[] { userId }, contacts = new[] { contactId }, attach = true,
            trigger = new { type = "cron", expression = "0 6 * * *" }, parameters = new { range = JsonNode.Parse(Range) },
        });
        await PostAsync(admin, $"report-schedules/{schedule["id"]!.GetValue<Guid>()}/run-now", new { });

        var own = await MailAsync("mail@site.test", "Daily alarms");
        own["Attachments"]!.AsArray().Count.ShouldBe(3);
        var outside = await MailAsync("insurer@site.test", "Daily alarms");
        outside["Subject"]!.GetValue<string>().ShouldStartWith("Rapport disponible");
        var files = outside["Attachments"]!.AsArray();
        files.Select(f => Path.GetExtension(f!["FileName"]!.GetValue<string>())).ShouldBe([".html", ".xlsx", ".zip"], ignoreOrder: true);
        files.ShouldAllBe(f => f!["Size"]!.GetValue<long>() > 100);

        // The contact has the report of the owner and is in the audit trail.
        await using var connection = new NpgsqlConnection(node.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var sent = new NpgsqlCommand("SELECT count(*) FROM wp_reports.runs WHERE delivered_at IS NOT NULL AND schedule = @id", connection);
        sent.Parameters.AddWithValue("id", schedule["id"]!.GetValue<Guid>());
        await ApiNodeFixture.PollAsync(async () => (long)(await sent.ExecuteScalarAsync(Ct))! == 2, TimeSpan.FromSeconds(20), "both runs are noted as delivered", Ct);
        var now = DateTimeOffset.UtcNow;
        (await admin.GetStringAsync($"api/v1/audit?action=reports.sentExternal&from={now.AddHours(-1):yyyy-MM-ddTHH:mm:ssZ}&to={now.AddHours(1):yyyy-MM-ddTHH:mm:ssZ}", Ct)).ShouldContain(contactId.ToString());
    }

    private static int Count(string html, string text) => html.Split($"<bdi>{text}</bdi>").Length - 1;

    private async Task<List<string>> KeysAsync(string token)
    {
        using var client = node.Client(token);
        return [.. JsonNode.Parse(await client.GetStringAsync("api/v1/report-templates", Ct))!["items"]!.AsArray().Select(t => t!["key"]!.GetValue<string>())];
    }

    private async Task<(HttpStatusCode Status, string Body)> PreviewAsync(string token, string template, string? culture = null, (string Name, string Value)? more = null, string range = Range)
    {
        using var client = node.Client(token);
        var parameters = new JsonObject { ["range"] = JsonNode.Parse(range) };
        if (more is { } extra)
        {
            parameters[extra.Name] = extra.Value;
        }

        using var response = await client.PostAsJsonAsync("api/v1/reports/preview", new { template, culture, parameters }, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        return (response.StatusCode, response.IsSuccessStatusCode ? JsonNode.Parse(body)!["html"]!.GetValue<string>() : body);
    }

    /// <summary>Creates an object; without content, deletes it.</summary>
    /// <returns>What the publish answered.</returns>
    private async Task<string> PublishAsync(string type, string name, string? content, Guid? id = null, bool refused = false)
    {
        using var admin = node.Client(node.AdminToken);
        using var created = await admin.PostAsJsonAsync("api/v1/drafts", new { name }, Ct);
        var draft = JsonNode.Parse(await created.Content.ReadAsStringAsync(Ct))!["id"]!.GetValue<Guid>();
        var (tag, _) = await SendAsync(HttpMethod.Put, $"api/v1/drafts/{draft}/entries", created.Headers.ETag!.Tag,
            new { @ref = new { type, id = id ?? Guid.CreateVersion7() }, operation = content is null ? "delete" : "create", content = content is null ? null : JsonNode.Parse(content) }, true);
        return (await SendAsync(HttpMethod.Post, $"api/v1/drafts/{draft}/publish", tag, new { comment = "a report" }, !refused)).Body;

        async Task<(string Tag, string Body)> SendAsync(HttpMethod method, string url, string etag, object body, bool success)
        {
            using var request = new HttpRequestMessage(method, url) { Content = JsonContent.Create(body) };
            request.Headers.TryAddWithoutValidation("If-Match", etag);
            using var response = await admin.SendAsync(request, Ct);
            var answer = await response.Content.ReadAsStringAsync(Ct);
            response.IsSuccessStatusCode.ShouldBe(success, answer);
            return (response.Headers.ETag?.Tag ?? string.Empty, answer);
        }
    }
}
