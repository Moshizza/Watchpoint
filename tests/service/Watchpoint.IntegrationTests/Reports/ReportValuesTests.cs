using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using NodaTime;
using Npgsql;
using Shouldly;
using Watchpoint.IntegrationTests.Api;
using Xunit;

namespace Watchpoint.IntegrationTests.Reports;

/// <summary>The values of the standard reports (spec RPT §5): a month of data, long before that of the other tests, and what SQL says about it.</summary>
public sealed partial class ReportsHostTests
{
    private const string Zone = "Europe/Paris";

    /// <summary>Two months: the one of the report and the one before it. Every number follows from <c>n</c>, so each run sees the same.</summary>
    private const string Seed = """
        CREATE SCHEMA report_values;
        CREATE TABLE report_values.doors AS SELECT ordinality - 1 AS door, id, location, 'Door ' || (ordinality - 1) AS name FROM unnest(@devices, @locations) WITH ORDINALITY AS d(id, location, ordinality);
        CREATE TABLE report_values.names AS SELECT id, name FROM unnest(@ids, @names) AS x(id, name);

        INSERT INTO wp_history.alarms (time, id, rule_id, rule_key, rule_version, source_id, source_kind, source_name, location_id, state, priority_initial, priority_final, count, last_occurrence_at,
                                       escalation_level, acknowledged_at, acknowledged_by, closed_at, closed_by, report, false_alarm)
        SELECT t, gen_random_uuid(), @rules[1 + n % 2], @keys[1 + n % 2], 1, d.id, 0, d.name, d.location, CASE WHEN n % 3 = 0 THEN 0 ELSE 4 END, 300, 1 + n * 37 % 1000, 1, t, 0,
               CASE WHEN n % 4 > 0 THEN t + (1 + n * 97 % 4000) * interval '1 second' END, CASE WHEN n % 4 > 0 THEN @users[1 + n / 7 % 2] END,
               CASE WHEN n % 3 > 0 THEN t + (4000 + n * 53 % 90000) * interval '1 second' END, CASE WHEN n % 3 > 0 THEN @users[1 + n / 5 % 2] END, 'Report ' || n, CASE WHEN n % 5 = 0 THEN true END
        FROM generate_series(0, 1499) n CROSS JOIN LATERAL (SELECT @from + n * interval '3456 seconds' AS t) x LEFT JOIN report_values.doors d ON d.door = n % 4;

        INSERT INTO wp_history.events (time, id, seq, kind, category, severity, entity_id, entity_kind, source_name, location_id, origin_type, payload, title_key, title_args)
        SELECT t, gen_random_uuid(), n, 'accessEvents.' || (ARRAY['granted', 'granted', 'granted', 'denied', 'duress'])[1 + n % 5], 0, 1, d.id, 0, d.name, d.location, 0,
               CASE WHEN n % 5 = 3 THEN jsonb_build_object('reason', jsonb_build_object('k', 'str', 'v', (ARRAY['expired', 'blocked', 'noRights', 'strange'])[1 + n / 5 % 4])) ELSE '{}' END, 'events.test.title', '{}'
        FROM generate_series(0, 1999) n CROSS JOIN LATERAL (SELECT @from + n * interval '2592 seconds' + interval '1 second' AS t) x JOIN report_values.doors d ON d.door = n % 3;

        -- Every morning disarmed, every evening armed: ten minutes early, ten late, ninety late, or not at all.
        INSERT INTO wp_history.events (time, id, seq, kind, category, severity, entity_id, entity_kind, source_name, location_id, origin_type, payload, title_key, title_args)
        SELECT t, gen_random_uuid(), day, kind, 0, 1, d.id, 0, d.name, d.location, 0, jsonb_build_object('byRef', jsonb_build_object('k', 'str', 'v', 'Guard ' || day % 3)), 'events.test.title', '{}'
        FROM generate_series(0, 59) day JOIN report_values.doors d ON d.door < 2 CROSS JOIN LATERAL (VALUES
            (@from + day * interval '1 day' + interval '7 hours', 'armable.disarmed'),
            (@from + day * interval '1 day' + interval '18 hours' + (ARRAY[-10, 10, 90, NULL])[1 + (day + d.door) % 4] * interval '1 minute', 'armable.armed')) AS x(t, kind)
        WHERE t IS NOT NULL;

        -- One is away often, one over the change of the month and at its end; one only has faults.
        INSERT INTO wp_history.events (time, id, seq, kind, category, severity, entity_id, entity_kind, source_name, location_id, origin_type, payload, title_key, title_args)
        SELECT t, gen_random_uuid(), 1, kind, 1, CASE WHEN kind = 'health.cameOnline' THEN 1 WHEN kind = 'health.wentOffline' THEN 4 ELSE 5 END, d.id, 0, d.name, d.location, 0, '{}', 'events.test.title', '{}'
        FROM (SELECT 0, @from + n * interval '3 days' + interval '1 hour', 'health.wentOffline' FROM generate_series(0, 19) n
              UNION ALL SELECT 0, @from + n * interval '3 days' + interval '1 hour' + (n + 1) * interval '7 minutes', 'health.cameOnline' FROM generate_series(0, 19) n
              UNION ALL VALUES (1, @from + interval '29 days', 'health.wentOffline'), (1, @from + interval '30 days 2 hours', 'health.cameOnline'), (1, @from + interval '59 days', 'health.wentOffline')
              UNION ALL SELECT 2, @from + n * interval '5 days', 'health.faultRaised' FROM generate_series(1, 11) n) AS x(at, t, kind)
        JOIN report_values.doors d ON d.door = x.at;

        INSERT INTO wp_history.events (time, id, seq, kind, category, severity, entity_id, entity_kind, source_name, location_id, origin_type, origin_id, payload, title_key, title_args)
        SELECT @from + n * interval '1 day' + interval '3 minutes', gen_random_uuid(), n, 'operator.note', 3, 1, d.id, 0, d.name, d.location, 1, @users[1 + n % 2],
               jsonb_build_object('text', jsonb_build_object('k', 'str', 'v', 'Round ' || n || ', "all" is well')), 'events.test.title', '{}'
        FROM generate_series(0, 59) n JOIN report_values.doors d ON d.door = n % 3;

        INSERT INTO wp_history.commands (time, id, device_id, device_name, path, arguments, issuer, issuer_user, reason, risk, priority, state, completed_at, attempt)
        SELECT @from + n * interval '3 hours' + interval '5 minutes', gen_random_uuid(), d.id, d.name, (ARRAY['restart', 'unlock', 'lock'])[1 + n / 4 % 3], '{}', jsonb_build_object('type', 'user', 'userId', @users[1 + n / 3 % 2]), @users[1 + n / 3 % 2],
               'Reason ' || n, 0, 2, n % 12, @from + n * interval '3 hours' + interval '6 minutes', 1
        FROM generate_series(0, 479) n JOIN report_values.doors d ON d.door = n % 3;

        INSERT INTO wp_maintenance.periods (id, scope, reason, started_by, started_at, expected_end, auto_end, notifications, pause_automations, ended_at, ended_by, row_version)
        SELECT gen_random_uuid(), CASE WHEN n % 2 = 0 THEN '{"wholeSite":true}' ELSE jsonb_build_object('wholeSite', false, 'locations', jsonb_build_array(d.location)) END, 'Work ' || n, @users[1 + n % 2],
               @from + n * interval '5 days', @from + n * interval '5 days' + interval '1 day', true, 0, false, @from + n * interval '5 days' + n * interval '1 hour', @users[1], 1
        FROM generate_series(1, 11) n JOIN report_values.doors d ON d.door = 0;

        INSERT INTO wp_audit.records (chain_id, sequence, occurred_at, recorded_at, action, outcome, severity, actor, actor_id, objects, object_ids, reason, prev_hash, hash)
        SELECT 'report-values', n, @from + n * interval '7 hours', @from + n * interval '7 hours', (ARRAY['reports.scheduleCreated', 'reports.scheduleChanged', 'reports.scheduleDeleted'])[1 + n % 3], n % 3, 0,
               r.actor, r.actor_id, r.objects, r.object_ids, CASE WHEN n % 2 = 0 THEN 'Because ' || n END, '\x00', '\x00'
        FROM generate_series(1, 200) n CROSS JOIN (SELECT * FROM wp_audit.records WHERE jsonb_array_length(objects) = 1 AND objects->0->>'id' = @users[1]::text ORDER BY id LIMIT 1) r;
        """;

    private const string AlarmNumbers = """
        count(*) AS "Alarms", count(a.acknowledged_at) AS "Acknowledged", count(a.closed_at) AS "Closed", count(*) FILTER (WHERE a.false_alarm) AS "False alarms",
        avg(extract(epoch FROM a.acknowledged_at - a.time))::float8 AS "Mean time to acknowledge", percentile_cont(0.9) WITHIN GROUP (ORDER BY extract(epoch FROM a.acknowledged_at - a.time)::float8) AS "90% acknowledged within",
        max(extract(epoch FROM a.acknowledged_at - a.time))::float8 AS "Longest time to acknowledge", avg(extract(epoch FROM a.closed_at - a.time))::float8 AS "Mean time to close",
        percentile_cont(0.9) WITHIN GROUP (ORDER BY extract(epoch FROM a.closed_at - a.time)::float8) AS "90% closed within"
        FROM wp_history.alarms a LEFT JOIN report_values.names l ON l.id = a.location_id LEFT JOIN report_values.names r ON r.id = a.rule_id LEFT JOIN report_values.names u ON u.id = a.acknowledged_by
        """;

    private const string Band = "CASE WHEN a.priority_final < 100 THEN 'Critical' WHEN a.priority_final < 300 THEN 'High' WHEN a.priority_final < 600 THEN 'Medium' WHEN a.priority_final < 900 THEN 'Low' ELSE 'Info' END";

    /// <summary>When something was away in a range: from going offline to coming back, cut at the range.</summary>
    private const string Outages = """
        SELECT entity_id, greatest(time, @from) AS since, least(coalesce(back, @to), @to) AS until
        FROM (SELECT entity_id, time, kind, lead(time) OVER (PARTITION BY entity_id ORDER BY time) AS back FROM wp_history.events WHERE kind IN ('health.wentOffline', 'health.cameOnline') AND time >= @from - interval '31 days' AND time < @to) o
        WHERE kind = 'health.wentOffline' AND coalesce(back, @to) > @from
        """;

    /// <summary>What SQL says: for each sheet of each report, in order; the figures are one value each, for the month and the one before.</summary>
    private static readonly (string Template, string[] Figures, string[] Sheets)[] _reference =
    [
        ("std.alarmStatistics",
            [
                "SELECT count(*) FROM wp_history.alarms WHERE time >= @from AND time < @to",
                "SELECT avg(extract(epoch FROM acknowledged_at - time))::float8 FROM wp_history.alarms WHERE time >= @from AND time < @to",
                "SELECT percentile_cont(0.9) WITHIN GROUP (ORDER BY extract(epoch FROM acknowledged_at - time)::float8) FROM wp_history.alarms WHERE time >= @from AND time < @to",
                "SELECT count(*) FROM wp_history.alarms WHERE false_alarm AND time >= @from AND time < @to",
            ],
            [
                $"SELECT date_trunc('day', a.time, '{Zone}') AS \"Period\", {Band} AS \"Priority\", {AlarmNumbers} WHERE a.time >= @from AND a.time < @to GROUP BY 1, 2",
                $"SELECT r.name AS \"Rule\", {AlarmNumbers} WHERE a.time >= @from AND a.time < @to GROUP BY 1",
                $"SELECT a.source_name AS \"Source\", {AlarmNumbers} WHERE a.time >= @from AND a.time < @to GROUP BY 1",
                $"SELECT l.name AS \"Location\", {AlarmNumbers} WHERE a.time >= @from AND a.time < @to GROUP BY 1",
            ]),
        ("std.operatorPerformance",
            [
                "SELECT count(acknowledged_at) FROM wp_history.alarms WHERE time >= @from AND time < @to",
                "SELECT avg(extract(epoch FROM acknowledged_at - time))::float8 FROM wp_history.alarms WHERE time >= @from AND time < @to",
            ],
            [
                $"""
                SELECT "Operator", "Acknowledged", "Closed", "Mean time to acknowledge", "90% acknowledged within", "Longest time to acknowledge", "Mean time to close", "90% closed within"
                FROM (SELECT u.name AS "Operator", {AlarmNumbers} WHERE a.time >= @from AND a.time < @to AND a.acknowledged_by IS NOT NULL GROUP BY 1) x
                """,
            ]),
        ("std.shiftReport",
            [
                "SELECT count(*) FROM wp_history.alarms WHERE time >= @from AND time < @to",
                "SELECT count(acknowledged_at) FROM wp_history.alarms WHERE time >= @from AND time < @to",
                "SELECT count(closed_at) FROM wp_history.alarms WHERE time >= @from AND time < @to",
            ],
            [
                """
                SELECT e.time AS "Time", u.name AS "Author", e.source_name AS "Source", l.name AS "Location", e.payload->'text'->>'v' AS "Note"
                FROM wp_history.events e LEFT JOIN report_values.names u ON u.id = e.origin_id LEFT JOIN report_values.names l ON l.id = e.location_id WHERE e.category = 3 AND e.time >= @from AND e.time < @to
                """,
                $"""
                SELECT a.time AS "Raised", r.name AS "Rule", a.source_name AS "Source", l.name AS "Location", a.priority_final AS "Priority number", {Band} AS "Priority",
                       CASE a.state WHEN 0 THEN 'Active' ELSE 'Closed' END AS "State", a.acknowledged_at AS "Acknowledged at", u.name AS "Acknowledged by", extract(epoch FROM a.acknowledged_at - a.time)::float8 AS "Time to acknowledge",
                       a.closed_at AS "Closed at", c.name AS "Closed by", a.report AS "Report", a.false_alarm AS "False alarm"
                FROM wp_history.alarms a LEFT JOIN report_values.names l ON l.id = a.location_id LEFT JOIN report_values.names r ON r.id = a.rule_id LEFT JOIN report_values.names u ON u.id = a.acknowledged_by
                LEFT JOIN report_values.names c ON c.id = a.closed_by WHERE a.time >= @from AND a.time < @to
                """,
                """
                SELECT e.time AS "Time", CASE e.severity WHEN 4 THEN 'Offline' ELSE 'Fault' END AS "Severity", 'test' AS "Event", e.source_name AS "Source", l.name AS "Location", 'Health' AS "Category"
                FROM wp_history.events e LEFT JOIN report_values.names l ON l.id = e.location_id WHERE e.severity >= 3 AND e.time >= @from AND e.time < @to
                """,
            ]),
        ("std.accessSummary",
            [
                "SELECT count(*) FROM wp_history.events WHERE kind = 'accessEvents.granted' AND time >= @from AND time < @to",
                "SELECT count(*) FROM wp_history.events WHERE kind = 'accessEvents.denied' AND time >= @from AND time < @to",
                "SELECT count(*) FROM wp_history.events WHERE kind = 'accessEvents.duress' AND time >= @from AND time < @to",
            ],
            [
                $"""
                SELECT date_trunc('day', time, '{Zone}') AS "Period", count(*) FILTER (WHERE kind = 'accessEvents.granted') AS "Granted", count(*) FILTER (WHERE kind = 'accessEvents.denied') AS "Refused",
                       count(*) FILTER (WHERE kind = 'accessEvents.duress') AS "Duress", count(*) FILTER (WHERE kind = 'accessEvents.denied') / nullif(count(*) FILTER (WHERE kind <> 'accessEvents.duress'), 0)::float8 AS "Refused share"
                FROM wp_history.events WHERE kind LIKE 'accessEvents.%' AND time >= @from AND time < @to GROUP BY 1
                """,
                """
                SELECT e.time AS "Time", e.source_name AS "Source", l.name AS "Location",
                       CASE e.payload->'reason'->>'v' WHEN 'expired' THEN 'Expired' WHEN 'blocked' THEN 'Blocked' WHEN 'noRights' THEN 'No right' ELSE 'Other reason' END AS "Reason", 1 AS "Number"
                FROM wp_history.events e LEFT JOIN report_values.names l ON l.id = e.location_id WHERE e.kind = 'accessEvents.denied' AND e.time >= @from AND e.time < @to
                """,
                """
                SELECT e.source_name AS "Source", l.name AS "Location", count(*) FILTER (WHERE kind = 'accessEvents.granted') AS "Granted", count(*) FILTER (WHERE kind = 'accessEvents.denied') AS "Refused",
                       count(*) FILTER (WHERE kind = 'accessEvents.duress') AS "Duress", count(*) FILTER (WHERE kind = 'accessEvents.denied') / nullif(count(*) FILTER (WHERE kind <> 'accessEvents.duress'), 0)::float8 AS "Refused share"
                FROM wp_history.events e LEFT JOIN report_values.names l ON l.id = e.location_id WHERE kind LIKE 'accessEvents.%' AND e.time >= @from AND e.time < @to GROUP BY 1, 2
                """,
            ]),
        ("std.commandReport",
            [
                "SELECT count(*) FROM wp_history.commands WHERE time >= @from AND time < @to",
                "SELECT count(*) FROM wp_history.commands WHERE state IN (1, 6, 7) AND time >= @from AND time < @to",
                "SELECT count(*) FROM wp_history.commands WHERE state = 11 AND time >= @from AND time < @to",
            ],
            [
                $"""
                SELECT path AS "Command", {States} AS "State", count(*) AS "Number", count(*) FILTER (WHERE state IN (1, 6, 7)) AS "Failed", count(*) FILTER (WHERE state = 11) AS "Not verified"
                FROM wp_history.commands WHERE time >= @from AND time < @to GROUP BY 1, 2
                """,
                $"""
                SELECT c.time AS "Time", c.device_name AS "Source", c.path AS "Command", u.name AS "User", c.reason AS "Reason", {States} AS "State", c.completed_at AS "Completed at", 1 AS "Number"
                FROM wp_history.commands c LEFT JOIN report_values.names u ON u.id = c.issuer_user WHERE c.time >= @from AND c.time < @to
                """,
            ]),
        ("std.deviceAvailability",
            [
                $"SELECT count(*) FROM ({Outages}) o",
                $"SELECT sum(extract(epoch FROM until - since))::float8 FROM ({Outages}) o",
                "SELECT count(*) FROM wp_history.events WHERE kind = 'health.faultRaised' AND time >= @from AND time < @to",
            ],
            [
                $"""
                SELECT d.name AS "Source", l.name AS "Location", o.n AS "Outages", o.away AS "Offline", o.longest AS "Longest outage", 1 - o.away / extract(epoch FROM @to - @from)::float8 AS "Availability", f.n AS "Faults"
                FROM report_values.doors d LEFT JOIN report_values.names l ON l.id = d.location
                CROSS JOIN LATERAL (SELECT count(*) AS n, coalesce(sum(extract(epoch FROM until - since)), 0)::float8 AS away, max(extract(epoch FROM until - since))::float8 AS longest FROM ({Outages}) x WHERE x.entity_id = d.id) o
                CROSS JOIN LATERAL (SELECT count(*) AS n FROM wp_history.events e WHERE e.entity_id = d.id AND e.kind = 'health.faultRaised' AND e.time >= @from AND e.time < @to) f
                """,
            ]),
        ("std.intrusionSummary",
            [],
            [
                """
                WITH open AS (SELECT day + interval '8 hours' AS since, day + interval '18 hours' AS until FROM generate_series(@from, @to - interval '1 day', interval '1 day') day WHERE extract(isodow FROM day AT TIME ZONE 'UTC') < 6),
                     ends AS (SELECT until AS expected, coalesce(lead(since) OVER (ORDER BY since), @to) AS next FROM open)
                SELECT e.expected AS "Expected at", d.name AS "Source", l.name AS "Location",
                       CASE WHEN last.kind = 'armable.armed' OR later.time <= e.expected + interval '30 minutes' THEN 'On time' WHEN later.time IS NOT NULL THEN 'Late' ELSE 'Not armed' END AS "Result",
                       CASE WHEN last.kind <> 'armable.armed' THEN later.time END AS "Armed at", CASE WHEN last.kind <> 'armable.armed' THEN extract(epoch FROM later.time - e.expected)::float8 END AS "Delay", 1 AS "Number"
                FROM ends e JOIN report_values.doors d ON d.door < 2 LEFT JOIN report_values.names l ON l.id = d.location
                CROSS JOIN LATERAL (SELECT kind FROM wp_history.events x WHERE x.entity_id = d.id AND x.kind LIKE 'armable.%' AND x.time <= e.expected ORDER BY x.time DESC LIMIT 1) last
                LEFT JOIN LATERAL (SELECT time FROM wp_history.events x WHERE x.entity_id = d.id AND x.kind = 'armable.armed' AND x.time > e.expected AND x.time < e.next ORDER BY x.time LIMIT 1) later ON true
                """,
                """
                SELECT e.time AS "Time", e.source_name AS "Source", l.name AS "Location", 'test' AS "Event", e.payload->'byRef'->>'v' AS "By", 1 AS "Number"
                FROM wp_history.events e LEFT JOIN report_values.names l ON l.id = e.location_id WHERE e.kind LIKE 'armable.%' AND e.time >= @from AND e.time < @to
                """,
            ]),
        ("std.auditReport",
            [],
            [
                """
                SELECT occurred_at AS "Time", actor->>'displayName' AS "User", CASE action WHEN 'reports.scheduleCreated' THEN 'Report schedule created' WHEN 'reports.scheduleChanged' THEN 'Report schedule changed' ELSE 'Report schedule deleted' END AS "Action",
                       o.name AS "Object", (ARRAY['Success', 'Failure', 'Denied'])[outcome + 1] AS "Outcome", reason AS "Reason", 1 AS "Number"
                FROM wp_audit.records LEFT JOIN report_values.names o ON o.id::text = objects->0->>'id' WHERE occurred_at >= @from AND occurred_at < @to
                """,
                """
                SELECT p.started_at AS "Start", p.ended_at AS "End", extract(epoch FROM p.ended_at - p.started_at)::float8 AS "Duration",
                       CASE WHEN p.scope->>'wholeSite' = 'true' THEN @site ELSE l.name END AS "Location", u.name AS "User", p.reason AS "Reason"
                FROM wp_maintenance.periods p LEFT JOIN report_values.names u ON u.id = p.started_by LEFT JOIN report_values.names l ON l.id::text = p.scope->'locations'->>0 WHERE p.started_at >= @from AND p.started_at < @to
                """,
            ]),
    ];

    private const string States = "(ARRAY['Requested', 'Rejected', 'Waiting for approval', 'Queued', 'Sent', 'Succeeded', 'Failed', 'Timed out', 'Expired', 'Cancelled', 'Verified', 'Not verified'])[state + 1]";

    [Fact]
    public async Task RPT_I_001_The_standard_reports_have_the_values_that_SQL_computes()
    {
        var to = new DateTimeOffset(DateTimeOffset.UtcNow.Date, TimeSpan.Zero).AddDays(-10);
        var from = to.AddDays(-30);
        using var admin = node.Client(node.AdminToken);
        await PublishAsync("scheduling.calendar", "values", """
            {"key":"report-values","name":{"default":"Office"},"timeZone":"UTC","weekly":{"monday":[{"start":"08:00","end":"18:00"}],"tuesday":[{"start":"08:00","end":"18:00"}],"wednesday":[{"start":"08:00","end":"18:00"}],
             "thursday":[{"start":"08:00","end":"18:00"}],"friday":[{"start":"08:00","end":"18:00"}]},"exceptions":[],"holidaySets":[]}
            """);
        await using var connection = new NpgsqlConnection(node.ConnectionString);
        await connection.OpenAsync(Ct);
        var site = await SeedAsync(admin, connection, from.AddDays(-30));

        foreach (var (template, figures, sheets) in _reference)
        {
            var parameters = new JsonObject { ["range"] = new JsonObject { ["from"] = from.ToString("O"), ["to"] = to.ToString("O") } };
            if (template == "std.intrusionSummary")
            {
                parameters["calendar"] = "report-values";
            }

            var files = await RunAsync(admin, template, parameters);
            var csv = Csv(files["csv"]);
            var expected = new List<DataTable>();
            if (figures.Length > 0)
            {
                var table = new DataTable { Columns = { { "Value", typeof(object) }, { "Period before", typeof(object) } } };
                foreach (var figure in figures)
                {
                    table.Rows.Add((await ReadAsync(connection, figure, from, to, site)).Rows[0][0], (await ReadAsync(connection, figure, from.AddDays(-30), from, site)).Rows[0][0]);
                }

                expected.Add(table);
            }

            foreach (var sheet in sheets)
            {
                expected.Add(await ReadAsync(connection, sheet, from, to, site));
            }

            csv.Count.ShouldBe(expected.Count, template);
            var html = WebUtility.HtmlDecode(Encoding.UTF8.GetString(files["html"]));
            using var workbook = new XLWorkbook(new MemoryStream(files["xlsx"]));
            workbook.Worksheets.Count.ShouldBe(expected.Count + 1, template);
            for (var i = 0; i < expected.Count; i++)
            {
                var name = $"{template}, sheet {i + 1}";
                var want = expected[i];
                want.Rows.Count.ShouldBeGreaterThan(0, name);
                var isFigures = i == 0 && figures.Length > 0;
                if (!isFigures)
                {
                    csv[i][0].ShouldBe(want.Columns.Cast<DataColumn>().Select(c => c.ColumnName), ignoreOrder: true, name);
                }

                var columns = csv[i][0].Select(h => want.Columns.IndexOf(h)).ToList();
                var rows = want.Rows.Cast<DataRow>().Select(r => string.Join('|', columns.Where(c => c >= 0).Select(c => Normal(r[c])))).ToList();
                var got = csv[i].Skip(1).Select(r => string.Join('|', r.Where((_, c) => columns[c] >= 0).Select(Normal))).ToList();
                if (isFigures && csv[i][0].Count == 3 && template == "std.shiftReport")
                {
                    // Two of its figures are not compared with the period before.
                    rows = [rows[0], .. rows.Skip(1).Select(r => r.Split('|')[0] + "|")];
                }

                got.ShouldBe(rows, ignoreOrder: !isFigures, name);
                Xlsx(workbook.Worksheet(i + 2), csv[i][0].Count).ShouldBe(csv[i].Select(r => string.Join('|', r.Select(Normal))), name + " as XLSX");
                foreach (var text in want.Columns.Cast<DataColumn>().Where(c => c.ColumnName is "Source" or "Rule" or "Operator" or "Result" or "Reason" or "Note").SelectMany(c => want.Rows.Cast<DataRow>().Select(r => r[c]))
                             .OfType<string>().Distinct().Take(50))
                {
                    html.ShouldContain(text, customMessage: name + " as HTML");
                }
            }
        }
    }

    [Fact]
    public async Task RPT_I_005_The_alarm_statistics_of_a_year_with_5000_devices_are_made_in_less_than_30_seconds()
    {
        // A year that no other test looks at.
        var to = new DateTimeOffset(DateTimeOffset.UtcNow.Date, TimeSpan.Zero).AddDays(-80);
        var from = to.AddDays(-365);
        using var admin = node.Client(node.AdminToken);
        await using var connection = new NpgsqlConnection(node.ConnectionString);
        await connection.OpenAsync(Ct);
        await using (var seed = new NpgsqlCommand("""
            INSERT INTO wp_history.alarms (time, id, rule_id, rule_key, rule_version, source_id, source_kind, source_name, state, priority_initial, priority_final, count, last_occurrence_at, escalation_level, acknowledged_at, closed_at)
            SELECT t, gen_random_uuid(), r.id, r.key, 1, ('00000000-0000-7000-8000-' || lpad((n % 5000)::text, 12, '0'))::uuid, 0, 'Sensor ' || n % 5000, 4, 300, 1 + n % 1000, 1, t, 0,
                   t + n % 900 * interval '1 second', t + interval '1 hour'
            FROM generate_series(0, 999999) n CROSS JOIN LATERAL (SELECT @from + n * interval '31 seconds' AS t) x
            JOIN (SELECT key, id, row_number() OVER (ORDER BY key) - 1 AS at, count(*) OVER () AS of FROM wp_alarms.rules) r ON r.at = n % r.of;
            ANALYZE wp_history.alarms;
            """, connection) { CommandTimeout = 300 }) // Only the preparation: the 30 seconds below are for the report.
        {
            seed.Parameters.AddWithValue("from", from.UtcDateTime);
            await seed.ExecuteNonQueryAsync(Ct);
        }

        var watch = Stopwatch.StartNew();
        var files = await RunAsync(admin, "std.alarmStatistics", new JsonObject { ["range"] = new JsonObject { ["from"] = from.ToString("O"), ["to"] = to.ToString("O") } });
        var elapsed = watch.Elapsed;
        TestContext.Current.TestOutputHelper?.WriteLine($"The year took {elapsed}.");
        Csv(files["csv"])[0][1][1].ShouldBe("1000000");
        elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30));
    }

    /// <returns>The name of the site.</returns>
    private async Task<string> SeedAsync(HttpClient admin, NpgsqlConnection connection, DateTimeOffset from)
    {
        async Task<List<JsonNode>> ItemsAsync(string path)
        {
            var answer = JsonNode.Parse(await admin.GetStringAsync("api/v1/" + path, Ct))!;
            return [.. (answer as JsonArray ?? answer["items"]!.AsArray()).Select(i => i!)];
        }

        static string Text(JsonNode name) => name is JsonObject o ? (o["translations"]?["en"] ?? o["default"])!.GetValue<string>() : name.GetValue<string>();
        static Guid Id(JsonNode item) => item["id"]!.GetValue<Guid>();
        var locations = (await ItemsAsync("locations")).ToDictionary(Id);
        string PathOf(JsonNode location) => location["parentId"] is { } parent && locations[parent.GetValue<Guid>()] is { } above && above["parentId"] is not null ? PathOf(above) + " / " + Text(location["name"]!) : Text(location["name"]!);
        var devices = (await ItemsAsync("devices?limit=3")).ToList();
        var places = locations.Values.Where(l => l["parentId"] is not null).Take(2).ToList();
        (devices.Count, places.Count).ShouldBe((3, 2));
        var rules = (await ItemsAsync("alarm-rules")).Take(2).ToList();
        var users = (await ItemsAsync("users")).Where(u => u["login"]!.GetValue<string>().StartsWith("report-", StringComparison.Ordinal)).Take(2).ToList();
        users.Count.ShouldBe(2);
        await using var seed = new NpgsqlCommand(Seed, connection);
        seed.Parameters.AddWithValue("from", from.UtcDateTime);
        seed.Parameters.AddWithValue("devices", devices.Select(Id).ToArray());
        seed.Parameters.AddWithValue("locations", devices.Select((_, i) => Id(places[i % 2])).ToArray());
        seed.Parameters.AddWithValue("rules", rules.Select(Id).ToArray());
        seed.Parameters.AddWithValue("keys", rules.Select(r => r["key"]!.GetValue<string>()).ToArray());
        seed.Parameters.AddWithValue("users", users.Select(Id).ToArray());
        seed.Parameters.AddWithValue("ids", locations.Keys.Concat(rules.Select(Id)).Concat(users.Select(Id)).ToArray());
        seed.Parameters.AddWithValue("names", locations.Values.Select(PathOf).Concat(rules.Select(r => Text(r["name"]!))).Concat(users.Select(u => Text(u["displayName"]!))).ToArray());
        await seed.ExecuteNonQueryAsync(Ct);
        return Text(JsonNode.Parse(await admin.GetStringAsync("api/v1/site", Ct))!["name"]!);
    }

    private static async Task<DataTable> ReadAsync(NpgsqlConnection connection, string sql, DateTimeOffset from, DateTimeOffset to, string site)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("from", from.UtcDateTime);
        command.Parameters.AddWithValue("to", to.UtcDateTime);
        command.Parameters.AddWithValue("site", site);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var table = new DataTable();
        for (var i = 0; i < reader.FieldCount; i++)
        {
            table.Columns.Add(reader.GetName(i), typeof(object));
        }

        while (await reader.ReadAsync(Ct))
        {
            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            table.Rows.Add(values);
        }

        return table;
    }

    /// <summary>Makes a report as a person does.</summary>
    /// <returns>Its files by format.</returns>
    private static async Task<Dictionary<string, byte[]>> RunAsync(HttpClient client, string template, JsonObject parameters, string[]? formats = null)
    {
        using var started = await client.PostAsJsonAsync("api/v1/reports/runs", new { template, formats = formats ?? _formats, parameters, culture = "en", timeZone = Zone }, Ct);
        started.StatusCode.ShouldBe(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync(Ct));
        var job = JsonNode.Parse(await started.Content.ReadAsStringAsync(Ct))!["jobId"]!.GetValue<Guid>();
        JsonNode? done = null;
        await ApiNodeFixture.PollAsync(async () => (done = JsonNode.Parse(await client.GetStringAsync($"api/v1/jobs/{job}", Ct)))!["status"]!.GetValue<string>() != "running", TimeSpan.FromSeconds(60), template + " is made", Ct);
        done!["status"]!.GetValue<string>().ShouldBe("succeeded", template + done.ToJsonString());
        var run = JsonNode.Parse(await client.GetStringAsync($"api/v1/reports/runs/{done["result"]!["run"]!.GetValue<Guid>()}", Ct))!;
        Dictionary<string, byte[]> files = [];
        foreach (var output in run["outputs"]!.AsArray())
        {
            files[output!["format"]!.GetValue<string>()] = await client.GetByteArrayAsync($"api/v1/files/{output["fileId"]!.GetValue<Guid>()}/content", Ct);
        }

        return files;
    }

    /// <summary>The sheets of a report as CSV: rows of fields, the headings first.</summary>
    private static List<List<List<string>>> Csv(byte[] file)
    {
        if (file is not [(byte)'P', (byte)'K', ..])
        {
            return [Rows(Encoding.UTF8.GetString(file))];
        }

        using var zip = new ZipArchive(new MemoryStream(file));
        return [.. zip.Entries.OrderBy(e => e.Name, StringComparer.Ordinal).Select(e =>
        {
            using var reader = new StreamReader(e.Open(), Encoding.UTF8);
            return Rows(reader.ReadToEnd());
        })];

        static List<List<string>> Rows(string text) => [.. text.TrimStart('\ufeff').Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Select(line =>
        {
            List<string> fields = [string.Empty];
            var quoted = false;
            foreach (var c in line)
            {
                if (c == '"')
                {
                    // A doubled one inside: the second opens again and counts.
                    fields[^1] += !quoted && fields[^1].Length > 0 ? "\"" : string.Empty;
                    quoted = !quoted;
                }
                else if (c == ',' && !quoted)
                {
                    fields.Add(string.Empty);
                }
                else
                {
                    fields[^1] += c;
                }
            }

            return fields;
        })];
    }

    /// <summary>The rows of a sheet of a workbook, in the form of <see cref="Normal"/>.</summary>
    private static List<string> Xlsx(IXLWorksheet sheet, int columns) => [.. sheet.RowsUsed().Select(row => string.Join('|', Enumerable.Range(1, columns).Select(c =>
    {
        var cell = row.Cell(c);
        return cell.Value.Type switch
        {
            XLDataType.Blank => string.Empty,
            XLDataType.DateTime => Normal(LocalDateTime.FromDateTime(cell.GetDateTime()).InZoneLeniently(DateTimeZoneProviders.Tzdb[Zone]).ToDateTimeOffset()),
            XLDataType.TimeSpan => Normal(cell.GetTimeSpan().TotalSeconds),
            XLDataType.Number => Normal(cell.GetDouble() * (cell.Style.NumberFormat.Format.Contains("[h]", StringComparison.Ordinal) ? 86_400 : 1)),
            _ => Normal(cell.GetText()),
        };
    })))];

    /// <summary>One form for a value of the database and the text of it in a file.</summary>
    private static string Normal(object value) => value switch
    {
        DBNull => string.Empty,
        bool yes => yes ? "true" : "false",
        DateTime time => Normal(new DateTimeOffset(time)),
        DateTimeOffset time => time.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        string text when text.Length == 25 && DateTimeOffset.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) => Normal(time),
        string text when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) => Normal(number),
        string text => text is "Yes" ? "true" : text,
        _ => Math.Round(Convert.ToDouble(value, CultureInfo.InvariantCulture), 3).ToString(CultureInfo.InvariantCulture),
    };
}
