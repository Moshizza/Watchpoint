using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.IntegrationTests.Host;
using Xunit;

namespace Watchpoint.IntegrationTests.Alarms;

/// <summary>Standard templates, alarm actions, escalation and history through a real host with the simulator (spec ALM §4.4, §11, §14–§15, HIS §5).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "I")]
[Trait("spec", "ALM")]
[Collection(SerialHostProcesses.Name)]
public sealed class AlarmActionIntegrationTests(AlarmActionNodeFixture node) : IClassFixture<AlarmActionNodeFixture>
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(120);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<HttpClient> AdminAsync() => node.Client(await node.SignInAsync("desktop", Ct));

    private static async Task<AlarmDto> UntilAsync(HttpClient client, Func<AlarmDto, bool> match, string because)
    {
        AlarmDto? found = null;
        await ApiNodeFixture.PollAsync(async () =>
            (found = (await client.GetFromJsonAsync<List<AlarmDto>>("api/v1/alarms", AlarmActionNodeFixture.Json, Ct))!.FirstOrDefault(match)) is not null,
            _wait, because, Ct);
        return found!;
    }

    /// <summary>Waits until the alarm's timeline (from HIS) holds an entry that <paramref name="match"/> accepts.</summary>
    private static async Task<JsonArray> TimelineUntilAsync(HttpClient client, Guid alarm, Func<JsonNode, bool> match, string because)
    {
        JsonArray timeline = [];
        await ApiNodeFixture.PollAsync(async () =>
        {
            timeline = JsonNode.Parse(await client.GetStringAsync($"api/v1/alarms/{alarm}", Ct))!["timeline"]!.AsArray();
            return timeline.Any(e => match(e!));
        }, _wait, because, Ct);
        return timeline;
    }

    private static string Kind(JsonNode entry) => entry["kind"]!.GetValue<string>();

    [Fact]
    public async Task ALM_I_011_Default_templates_are_installed_after_the_simulator_import()
    {
        using var admin = await AdminAsync();
        string[] expected = ["std.ac.door.forced", "std.ac.door.heldOpen", "std.intrusion.zone.alarm", "std.health.offline", "std.health.fault"];

        JsonArray templates = [];
        await ApiNodeFixture.PollAsync(async () =>
        {
            templates = JsonNode.Parse(await admin.GetStringAsync("api/v1/alarm-rule-templates", Ct))!.AsArray();
            return expected.All(k => templates.Any(t => t!["key"]!.GetValue<string>() == k && t["installed"]!.GetValue<bool>()));
        }, _wait, "the templates named by the imported device types are installed", Ct);

        var rules = JsonNode.Parse(await admin.GetStringAsync("api/v1/alarm-rules", Ct))!.AsArray();
        foreach (var key in expected)
        {
            var template = templates.Single(t => t!["key"]!.GetValue<string>() == key)!;
            template["dismissed"]!.GetValue<bool>().ShouldBeFalse();
            template["changed"]!.GetValue<bool>().ShouldBeFalse();
            var rule = rules.Single(r => r!["templateKey"]?.GetValue<string>() == key)!;
            rule["id"]!.GetValue<Guid>().ShouldBe(template["ruleId"]!.GetValue<Guid>());
        }
    }

    [Fact]
    public async Task ALM_I_012_Alarm_action_command_opens_the_forced_door_in_the_simulator()
    {
        using var admin = await AdminAsync();
        var alarm = await UntilAsync(admin, a => a.RuleKey == AlarmActionNodeFixture.OpenRule, "the forced door raises the alarm with the open action");
        alarm.Device.ShouldNotBeNull();

        var timeline = await TimelineUntilAsync(admin, alarm.Id, e => Kind(e) == "alarm.actionExecuted", "the action outcome is on the alarm timeline");
        var executed = timeline.First(e => Kind(e!) == "alarm.actionExecuted")!["body"]!.ToJsonString();
        executed.ShouldContain("\"command\"");
        executed.ShouldContain("\"succeeded\"");

        // The simulator executed the command on the source door: it reports the door opened.
        string window = $"from={Uri.EscapeDataString(alarm.RaisedAt.AddMinutes(-1).ToString("O", CultureInfo.InvariantCulture))}"
            + $"&to={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(5).ToString("O", CultureInfo.InvariantCulture))}";
        await ApiNodeFixture.PollAsync(async () =>
            JsonNode.Parse(await admin.GetStringAsync($"api/v1/events?{window}&kind=openable.opened&limit=50", Ct))!["items"]!.AsArray()
                .Any(e => e!["source"]?["entityId"]?.GetValue<Guid>() == alarm.Device),
            _wait, "the simulator door opened", Ct);
    }

    [Fact]
    public async Task ALM_I_013_Unacknowledged_alarm_escalates_end_to_end()
    {
        using var admin = await AdminAsync();

        // Real time on a real host: the step runs 5 s after the raise while nobody acknowledges.
        var escalated = await UntilAsync(admin, a => a.RuleKey == AlarmActionNodeFixture.EscalateRule && a.Priority == 50,
            "the unacknowledged alarm is raised to priority 50");
        escalated.AcknowledgedAt.ShouldBeNull();

        var timeline = await TimelineUntilAsync(admin, escalated.Id,
            e => Kind(e) == "alarm.actionExecuted" && e["body"]!.ToJsonString().Contains("\"notify\"", StringComparison.Ordinal),
            "the escalation's notify action is on the timeline");
        timeline.ShouldContain(e => Kind(e!) == "alarm.escalated");
    }

    [Fact]
    public async Task ALM_I_014_Alarms_are_consumed_into_history_and_the_timeline()
    {
        using var admin = await AdminAsync();
        var alarm = await UntilAsync(admin, a => a.RuleKey == AlarmActionNodeFixture.OpenRule && a.AcknowledgedAt is null,
            "an unacknowledged alarm of the open rule");

        using var ack = await admin.PostAsync($"api/v1/alarms/{alarm.Id}/acknowledge", null, Ct);
        ack.StatusCode.ShouldBeOneOf(HttpStatusCode.NoContent, HttpStatusCode.Conflict);

        var timeline = await TimelineUntilAsync(admin, alarm.Id, e => Kind(e) == "alarm.acknowledged", "the acknowledgement reaches the HIS timeline");
        timeline.ShouldContain(e => Kind(e!) == "alarm.raised");

        // HIS folds the records into one row per alarm (HIS §5).
        await using var connection = new NpgsqlConnection(node.ConnectionString);
        await connection.OpenAsync(Ct);
        await ApiNodeFixture.PollAsync(async () =>
        {
            await using var command = new NpgsqlCommand("SELECT rule_key, acknowledged_at FROM wp_history.alarms WHERE id = @id", connection);
            command.Parameters.AddWithValue("id", alarm.Id);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            return await reader.ReadAsync(Ct) && reader.GetString(0) == AlarmActionNodeFixture.OpenRule && !reader.IsDBNull(1);
        }, _wait, "the history row of the alarm is acknowledged", Ct);
    }
}
