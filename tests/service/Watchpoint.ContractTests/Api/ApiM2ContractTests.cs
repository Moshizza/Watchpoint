using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Connections;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Api.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.ContractTests.Alarms;
using Watchpoint.ContractTests.Commands;
using Watchpoint.ContractTests.Integrations;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;
using static Watchpoint.ContractTests.Ingest;

namespace Watchpoint.ContractTests.Api;

/// <summary>API ↔ ALM and CMD: the live topics against the REST reads (integration matrix §3).</summary>
[Trait("layer", "C")]
[Trait("spec", "API")]
public sealed class ApiM2ContractTests(PostgresContainerFixture postgres)
{
    private static readonly PropertyPath _binary = PropertyPath.FromTrusted("binaryValue.value");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task X_API_ALM_C_001_Alarms_topic_snapshot_equals_the_REST_list_for_the_same_filter()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_API_ALM_C_001_Alarms_topic_snapshot_equals_the_REST_list_for_the_same_filter), Ct);
        var (token, _, _) = await node.SignInAsync("desktop", Ct);
        using var admin = node.Http(token);

        // Two rules on three inputs: six alarms, in several states, of two priorities.
        var (connection, inputs) = await AlarmSteps.DevicesAsync(node, ("generic.binary-input", null), ("generic.binary-input", null), ("generic.binary-input", null));
        var scope = new RuleScope(Types: [TypeId.FromTrusted("generic.binary-input")]);
        var low = await AlarmSteps.SaveAsync(node, AlarmSteps.Rule("contract.input.low", scope, new RuleTrigger.OnState("device.binaryValue.value")));
        var high = await AlarmSteps.SaveAsync(node, AlarmSteps.Rule("contract.input.high", scope, new RuleTrigger.OnState("device.binaryValue.value")) with { Priority = 700 });
        bool Mine(Alarm a) => a.RuleId == low.Id || a.RuleId == high.Id;
        await IngestAsync(node, [.. inputs.Select(i => Observe(i, connection, _binary, WpValue.Bool(true)))]);
        await Eventually.UntilAsync(() => AlarmSteps.Active(node).Count(Mine) == 6, TestTimeouts.Container, "six alarms raised", ct: Ct);
        await IngestAsync(node, [Observe(inputs[1], connection, _binary, WpValue.Bool(false))]);
        var acknowledged = AlarmSteps.Active(node).First(a => Mine(a) && a.Source.Device == inputs[2]);
        (await admin.PostAsync($"api/v1/alarms/{acknowledged.Id.Value}/acknowledge", null, Ct)).EnsureSuccessStatusCode();
        await Eventually.UntilAsync(() => AlarmSteps.Active(node).Count(a => Mine(a) && (a.State == AlarmState.ActiveResolved || a.AcknowledgedAt is not null)) == 3,
            TestTimeouts.Container, "two alarms resolved and one acknowledged", ct: Ct);

        // The alarms of the two rules, then only the high ones: the same filter as a topic filter and as a query string (ALM §8).
        await using var live = await LiveClient.StartAsync(node.BaseAddress, token, HttpTransportType.WebSockets, Ct);
        var rules = $"{low.Id.Value},{high.Id.Value}";
        (string Filter, string Query, int Expected)[] cases =
        [
            (JsonSerializer.Serialize(new { rules = new[] { low.Id.Value, high.Id.Value } }), $"rule={rules}", 6),
            (JsonSerializer.Serialize(new { rules = new[] { low.Id.Value, high.Id.Value }, minPriority = 500 }), $"rule={rules}&minPriority=500", 3),
        ];
        for (var i = 0; i < cases.Length; i++)
        {
            var (filter, query, expected) = cases[i];
            var subscription = "alarms-" + i;
            var result = await live.SubscribeAsync("alarms", filter, subscription, Ct);
            result.Error.ShouldBeNull();
            var snapshot = await Eventually.UntilAsync(() => live.SnapshotItems<AlarmDto>(subscription), TestTimeouts.Default, "the snapshot", ct: Ct);
            var rest = JsonSerializer.Deserialize<List<AlarmDto>>(await admin.GetStringAsync($"api/v1/alarms?{query}", Ct), ApiJson.Options)!;

            snapshot.Count.ShouldBe(expected, filter);
            snapshot.Select(a => a.Id).ShouldBe(rest.Select(a => a.Id), $"{filter}: the same alarms, in the same order");
            for (var j = 0; j < snapshot.Count; j++)
            {
                var (a, b) = (Json(snapshot[j]), Json(rest[j]));
                JsonNode.DeepEquals(a, b).ShouldBeTrue($"{filter}\nlive {a.ToJsonString()}\nREST {b.ToJsonString()}");
            }
        }

        static JsonNode Json(AlarmDto alarm) => JsonSerializer.SerializeToNode(alarm, ApiJson.Options)!;
    }

    [Fact]
    public async Task X_API_CMD_C_001_Commands_topic_delivers_every_transition_of_a_REST_requested_command_in_order()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_API_CMD_C_001_Commands_topic_delivers_every_transition_of_a_REST_requested_command_in_order), Ct);
        var (token, _, _) = await node.SignInAsync("desktop", Ct);
        using var admin = node.Http(token);
        var door = Simulators.DoorId(node, await Simulators.ConnectAsync(node, CommandSteps.Embedded(null)));

        await using var live = await LiveClient.StartAsync(node.BaseAddress, token, HttpTransportType.WebSockets, Ct);
        var result = await live.SubscribeAsync("commands", JsonSerializer.Serialize(new { deviceIds = new[] { door.Value } }), "door", Ct);
        result.Error.ShouldBeNull();
        await Eventually.UntilAsync(() => live.SnapshotItems<CommandLiveItem>("door"), TestTimeouts.Default, "the snapshot", ct: Ct);

        var id = await CommandSteps.RequestAsync(admin, door, "lockable.unlock");
        (await CommandSteps.UntilAsync(node, id, CommandSteps.IsFinal, "the unlock finished")).State.ShouldBe(CommandState.Verified);
        var deltas = await Eventually.UntilAsync(
            () => live.Deltas<CommandLiveItem>("door").Where(d => d.Item.Id == id.Value).ToList() is var found && found.Any(d => d.Item.State == "verified") ? found : null,
            TestTimeouts.Container, "the verified transition on the topic", ct: Ct);

        // One item per transition, in the order of the command's records in the log (CMD §6, §11).
        var transitions = (await node.ReadLogAsync(Ct)).Where(r => r.Envelope.Corr.Command == id && r.Envelope.Kind.StartsWith("command.", StringComparison.Ordinal))
            .OrderBy(r => r.Sequence).Select(r => r.Envelope.Kind["command.".Length..]).ToList();
        transitions.ShouldBe(["requested", "queued", "dispatched", "succeeded", "verified"]);
        deltas.Select(d => d.Item.State).ShouldBe(transitions, string.Join(", ", deltas.Select(d => $"{d.Sequence}:{d.Item.State}")));
        deltas.Select(d => d.Sequence).ShouldBeInOrder(SortDirection.Ascending);
        deltas.Select(d => d.Sequence).Distinct().Count().ShouldBe(deltas.Count, "a sequence per transition");
        deltas[^1].Item.VerifiedAt.ShouldNotBeNull();
        deltas.ShouldAllBe(d => d.Item.DeviceId == door.Value && d.Item.Command == "lockable.unlock");
    }
}
