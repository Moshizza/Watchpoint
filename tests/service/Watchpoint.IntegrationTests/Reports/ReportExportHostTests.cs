using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.IntegrationTests.Api;
using Xunit;

namespace Watchpoint.IntegrationTests.Reports;

/// <summary>The export folder through a real host (spec RPT §8.6).</summary>
public sealed partial class ReportsHostTests
{
    [Fact]
    public async Task RPT_I_021_A_schedule_writes_its_report_to_a_folder_of_the_settings_and_health_names_the_one_that_is_gone()
    {
        using var admin = node.Client(node.AdminToken);
        using var scheduler = node.Client(node.Scheduler);
        static object Body(string folder, string pattern, string template = "std.alarmStatistics") => new
        {
            name = "Export", template, formats = _formats, trigger = new { type = "cron", expression = "0 6 * * *" }, parameters = new { range = JsonNode.Parse(Range) },
            recipients = Array.Empty<Guid>(), export = new { folder, pattern },
        };
        async Task RefusedAsync(HttpClient client, object body, HttpStatusCode status, string? code = null)
        {
            using var response = await client.PostAsJsonAsync("api/v1/report-schedules", body, Ct);
            var text = await response.Content.ReadAsStringAsync(Ct);
            response.StatusCode.ShouldBe(status, text);
            text.ShouldContain(code ?? string.Empty);
        }

        // Only who manages all schedules, only a folder of the settings, only a name, no report about persons.
        (await scheduler.GetAsync("api/v1/report-schedules/folders", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await RefusedAsync(scheduler, Body("Archive", "{schedule}"), HttpStatusCode.Forbidden);
        await RefusedAsync(admin, Body(node.Archive.FullName, "{schedule}"), HttpStatusCode.BadRequest, "reports.export.folder_not_allowed");
        await RefusedAsync(admin, Body("Archive", "../{schedule}"), HttpStatusCode.BadRequest, "reports.export.pattern_invalid");
        await RefusedAsync(admin, Body("Archive", "{schedule}", "std.operatorPerformance"), HttpStatusCode.BadRequest, "reports.delivery.personal_data_external");

        await ApiNodeFixture.PollAsync(async () =>
        {
            var items = JsonNode.Parse(await admin.GetStringAsync("api/v1/health", Ct))!["items"]!.AsArray();
            JsonNode? Item(string name) => items.SingleOrDefault(i => i!["id"]!.GetValue<string>().EndsWith(".export." + name, StringComparison.Ordinal));
            return Item("Gone")?["message"]?["key"]!.GetValue<string>() == "health.messages.exportMissing" && Item("Archive") is { } good && good["status"]!.GetValue<string>() == "ok";
        }, TimeSpan.FromSeconds(60), "health names the folder that is gone", Ct);

        // The folders by name, with what is wrong; the way to them stays in the settings.
        var folders = await admin.GetStringAsync("api/v1/report-schedules/folders", Ct);
        folders.ShouldNotContain(node.Archive.FullName);
        JsonNode.Parse(folders)!["items"]!.AsArray().ToDictionary(f => f!["name"]!.GetValue<string>(), f => f!["problemCode"]?.GetValue<string>())
            .ShouldBe(new Dictionary<string, string?> { ["Archive"] = null, ["Gone"] = "reports.export.folder_missing" }, ignoreOrder: true);

        // A file of another program with the name of the report stays as it is.
        var taken = Path.Combine(node.Archive.FullName, "Export std.alarmStatistics.html");
        await File.WriteAllTextAsync(taken, "mine", Ct);
        using var created = await admin.PostAsJsonAsync("api/v1/report-schedules", Body("Archive", "{schedule} {template}"), Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var id = JsonNode.Parse(await created.Content.ReadAsStringAsync(Ct))!["id"]!.GetValue<Guid>();
        (await admin.PostAsJsonAsync($"api/v1/report-schedules/{id}/run-now", new { }, Ct)).IsSuccessStatusCode.ShouldBeTrue();
        string[] Names() => [.. node.Archive.EnumerateFiles().Select(f => f.Name).Order(StringComparer.Ordinal)];
        await ApiNodeFixture.PollAsync(() => Task.FromResult(Names().Length == 4 && Names().All(n => !n.StartsWith('.'))), TimeSpan.FromSeconds(90), "the files are in the folder", Ct);
        (await File.ReadAllTextAsync(taken, Ct)).ShouldBe("mine");
        Names().Select(Path.GetExtension).ShouldBe([".html", ".html", ".xlsx", ".zip"], ignoreOrder: true);
        var html = node.Archive.EnumerateFiles("*.html").Single(f => f.FullName != taken);
        Encoding.UTF8.GetString(await File.ReadAllBytesAsync(html.FullName, Ct)).ShouldContain("</html>");

        var now = DateTimeOffset.UtcNow;
        var trail = string.Empty;
        await ApiNodeFixture.PollAsync(async () => (trail = await admin.GetStringAsync($"api/v1/audit?action=reports.exported&from={now.AddHours(-1):yyyy-MM-ddTHH:mm:ssZ}&to={now.AddHours(1):yyyy-MM-ddTHH:mm:ssZ}", Ct))
            .Contains(html.Name, StringComparison.Ordinal), TimeSpan.FromSeconds(20), "the audit trail names the file", Ct);
        trail.ShouldNotContain(node.Archive.FullName);
    }
}
