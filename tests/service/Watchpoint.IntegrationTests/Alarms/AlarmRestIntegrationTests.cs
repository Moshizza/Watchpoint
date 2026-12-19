using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Json;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Xunit;

namespace Watchpoint.IntegrationTests.Alarms;

/// <summary>The alarm REST endpoints through a real host (spec ALM §8).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "I")]
[Trait("spec", "ALM")]
[Collection(SerialHostProcesses.Name)]
public sealed class AlarmRestIntegrationTests(AlarmNodeFixture node) : IClassFixture<AlarmNodeFixture>
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(120);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<HttpClient> AdminAsync() => node.Client(await node.SignInAsync("desktop", Ct));

    private static async Task<AlarmDto> OpenForcedAsync(HttpClient admin)
    {
        AlarmDto? found = null;
        await ApiNodeFixture.PollAsync(async () =>
            (found = (await admin.GetFromJsonAsync<List<AlarmDto>>("api/v1/alarms", AlarmNodeFixture.Json, Ct))!
                .FirstOrDefault(a => a.RuleKey == "it.analog.high" || a.RuleKey == "it.forced.nogrant")) is not null, _wait, "an open alarm", Ct);
        return found!;
    }

    [Fact]
    public async Task ALM_I_015_Counters_list_the_active_alarms()
    {
        using var admin = await AdminAsync();
        await OpenForcedAsync(admin);

        using var response = await admin.GetAsync("api/v1/alarms/counters", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task ALM_I_016_Unknown_alarm_is_not_found()
    {
        using var admin = await AdminAsync();

        using var response = await admin.PostAsync($"api/v1/alarms/{Guid.NewGuid()}/acknowledge", null, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ALM_I_017_Comment_is_added_to_the_alarm_timeline()
    {
        using var admin = await AdminAsync();
        var alarm = await OpenForcedAsync(admin);

        using var comment = await admin.PostAsJsonAsync($"api/v1/alarms/{alarm.Id}/comment", new { text = "checked on site" }, Ct);

        ((int)comment.StatusCode).ShouldBeLessThan(300);
        // The timeline is read from the history, which consumes the alarm records asynchronously.
        await ApiNodeFixture.PollAsync(async () => (await admin.GetStringAsync($"api/v1/alarms/{alarm.Id}", Ct)).Contains("checked on site", StringComparison.Ordinal), _wait, "the comment is in the timeline", Ct);
    }

    [Fact]
    public async Task ALM_I_018_Rule_validation_reports_diagnostics_without_saving()
    {
        using var admin = await AdminAsync();
        var invalid = AlarmNodeFixture.ForcedDoorRule() with
        {
            Key = "it.invalid",
            Trigger = new RuleTrigger.OnEvent(["no.such.kind"], null, new EndMode.Manual()),
        };

        using var validated = await admin.PostAsJsonAsync("api/v1/alarm-rules/validate", invalid, AlarmNodeFixture.Json, Ct);

        validated.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await validated.Content.ReadAsStringAsync(Ct)).ShouldContain("event_kind_unknown");
        (await admin.GetStringAsync("api/v1/alarm-rules", Ct)).ShouldNotContain("it.invalid");
    }

    [Fact]
    public async Task ALM_I_019_Rule_creation_is_refused_with_diagnostics_for_an_empty_scope()
    {
        using var admin = await AdminAsync();
        var rule = AlarmNodeFixture.ForcedDoorRule() with { Id = AlarmRuleId.New(), Key = "it.noscope", Scope = new RuleScope(), Name = LocalizedName.Of("x") };

        using var created = await admin.PostAsJsonAsync("api/v1/alarm-rules", rule, AlarmNodeFixture.Json, Ct);

        created.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await created.Content.ReadAsStringAsync(Ct)).ShouldContain("scope_empty");
    }

    [Fact]
    public async Task ALM_I_020_Alarm_endpoints_require_authentication()
    {
        using var anonymous = node.Client();

        using var response = await anonymous.GetAsync("api/v1/alarms", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
}
