using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http.Connections;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Alarms;

/// <summary>Alarms end to end through a real host with the simulator (spec ALM §7–§9).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "I")]
[Trait("spec", "ALM")]
[Collection(SerialHostProcesses.Name)]
public sealed class AlarmApiIntegrationTests(AlarmNodeFixture node) : IClassFixture<AlarmNodeFixture>
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(120);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<HttpClient> AdminAsync() => node.Client(await node.SignInAsync("desktop", Ct));

    private static async Task<List<AlarmDto>> ListAsync(HttpClient client)
    {
        using var response = await client.GetAsync("api/v1/alarms", Ct);
        if (!response.IsSuccessStatusCode)
        {
            // Keep the problem document (code, traceId) so a server error is diagnosable from the CI log.
            throw new InvalidOperationException($"GET api/v1/alarms failed ({(int)response.StatusCode}): {await response.Content.ReadAsStringAsync(Ct)}");
        }

        return (await response.Content.ReadFromJsonAsync<List<AlarmDto>>(AlarmNodeFixture.Json, Ct))!;
    }

    private static async Task<AlarmDto> UntilAsync(HttpClient client, Func<AlarmDto, bool> match, string because)
    {
        AlarmDto? found = null;
        await ApiNodeFixture.PollAsync(async () => (found = (await ListAsync(client)).FirstOrDefault(match)) is not null, _wait, because, Ct);
        return found!;
    }

    [Fact]
    public async Task ALM_I_001_Forced_door_raises_acknowledges_resolves_and_auto_closes_the_alarm()
    {
        using var admin = await AdminAsync();

        // Any open alarm of the rule that nobody acknowledged yet: it may already be resolved by the closedAgain event (that is
        // not asserted), but it cannot auto-close before the acknowledge below, so the acknowledge cannot conflict.
        var raised = await UntilAsync(admin, a => a.RuleKey == "it.door.forced" && a.AcknowledgedAt is null, "the forced door raises an unacknowledged alarm");

        using var ack = await admin.PostAsync($"api/v1/alarms/{raised.Id}/acknowledge", null, Ct);
        ack.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // closedAgain ends the condition: acknowledged + resolved → closed automatically, so it leaves the active list.
        await ApiNodeFixture.PollAsync(async () => (await ListAsync(admin)).All(a => a.Id != raised.Id), _wait, "the alarm auto-closes", Ct);

        using var detail = await admin.GetAsync($"api/v1/alarms/{raised.Id}", Ct);
        detail.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await detail.Content.ReadAsStringAsync(Ct)).ShouldContain("closed");
    }

    [Fact]
    public async Task ALM_I_004_Two_clients_acknowledging_the_same_alarm_have_one_winner()
    {
        using var first = await AdminAsync();
        using var second = await AdminAsync();
        var raised = await UntilAsync(first, a => a.RuleKey == "it.door.forced" && a.State == "active", "an active forced-door alarm");

        var results = await Task.WhenAll(
            first.PostAsync($"api/v1/alarms/{raised.Id}/acknowledge", null, Ct),
            second.PostAsync($"api/v1/alarms/{raised.Id}/acknowledge", null, Ct));

        // One acknowledge wins (204); the other is refused as a conflict (409) or is an idempotent repeat (204); never a server error.
        results.ShouldAllBe(r => r.StatusCode == HttpStatusCode.NoContent || r.StatusCode == HttpStatusCode.Conflict);
        results.ShouldContain(r => r.StatusCode == HttpStatusCode.NoContent);
        var after = (await ListAsync(first)).FirstOrDefault(a => a.Id == raised.Id);
        (after is null || after.AcknowledgedAt is not null).ShouldBeTrue();
    }

    [Fact]
    public async Task ALM_I_005_Live_alarms_topic_streams_raised_alarms_with_a_filter()
    {
        await using var client = await LiveClient.StartAsync(node.BaseAddress, await node.SignInAsync("desktop", Ct), HttpTransportType.WebSockets, Ct);

        var subscribed = await client.SubscribeAsync("alarms", $$"""{"rules":["{{node.ForcedRuleId}}"]}""", "alarms", Ct);
        subscribed.Error.ShouldBeNull();

        var deltas = await Eventually.UntilAsync(
            () => client.Deltas<AlarmDto>("alarms") is { Count: > 0 } found ? found : null, _wait, "an alarm delta", ct: Ct);
        deltas.ShouldAllBe(d => d.Item.RuleKey == "it.door.forced");
    }

    [Fact]
    public async Task ALM_I_007_Analog_threshold_alarm_is_raised_by_a_simulator_heat_spike()
    {
        using var admin = await AdminAsync();
        var alarm = await UntilAsync(admin, a => a.RuleKey == "it.analog.high", "the heat spike raises an alarm");
        alarm.Device.ShouldNotBeNull();
    }

    [Fact]
    public async Task ALM_I_008_Count_rule_raises_after_repeated_denied_access()
    {
        using var admin = await AdminAsync();
        AlarmDto alarm;
        try
        {
            alarm = await UntilAsync(admin, a => a.RuleKey == "it.denied.burst", "three denials raise the count alarm");
        }
        catch (Watchpoint.Testing.TestAssertionException)
        {
            // Diagnostics for CI: what the event journal and the alarm list held when the wait ran out.
            string window = $"from={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(-10).ToString("O", System.Globalization.CultureInfo.InvariantCulture))}&to={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(1).ToString("O", System.Globalization.CultureInfo.InvariantCulture))}";
            string events = await admin.GetStringAsync($"api/v1/events?{window}&kind=accessEvents.denied&limit=20", Ct);
            string alarms = await admin.GetStringAsync("api/v1/alarms", Ct);
            throw new InvalidOperationException($"No count alarm. Denied events: {events}\nAlarms: {alarms}");
        }

        alarm.Count.ShouldBeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task ALM_I_009_Sequence_rule_raises_for_forced_without_grant()
    {
        using var admin = await AdminAsync();
        await UntilAsync(admin, a => a.RuleKey == "it.forced.nogrant", "forced without a grant raises the sequence alarm");
    }
}
