using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Connections;
using Shouldly;
using Watchpoint.ContractTests.Alarms;
using Watchpoint.Events.Contracts;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;
using static Watchpoint.ContractTests.Ingest;

namespace Watchpoint.ContractTests.History;

/// <summary>HIS ↔ EVT and PIP (integration matrix §3).</summary>
[Trait("layer", "C")]
[Trait("spec", "HIS")]
public sealed class HisContractTests(PostgresContainerFixture postgres)
{
    private static readonly EventPath _changed = EventPath.FromTrusted("binaryValue.changed");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task X_EVT_HIS_C_001_Events_written_by_HIS_are_returned_by_the_journal_with_the_DTOs_of_the_live_topic()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_EVT_HIS_C_001_Events_written_by_HIS_are_returned_by_the_journal_with_the_DTOs_of_the_live_topic), Ct);
        var (token, _, _) = await node.SignInAsync("desktop", Ct);
        using var admin = node.Http(token);
        var (connection, devices) = await AlarmSteps.DevicesAsync(node, ("generic.binary-input", null));
        var input = devices[0];
        var from = DateTimeOffset.UtcNow.AddMinutes(-1);

        await using var live = await LiveClient.StartAsync(node.BaseAddress, token, HttpTransportType.WebSockets, Ct);
        var result = await live.SubscribeAsync("events", JsonSerializer.Serialize(new { entity = new[] { input.Value } }), "input", Ct);
        result.Error.ShouldBeNull();
        const int count = 12;
        await IngestAsync(node, [.. Enumerable.Range(0, count).Select(i => Changed(input, connection, i % 2 == 0))]);

        var delivered = await Eventually.UntilAsync(() => live.Deltas<EventLiveItem>("input") is { Count: count } d ? d : null, TestTimeouts.Container, "every event on the topic", ct: Ct);
        var query = $"api/v1/events?from={Uri.EscapeDataString(from.ToString("O", CultureInfo.InvariantCulture))}&to={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(1).ToString("O", CultureInfo.InvariantCulture))}&entity={input.Value}&limit=100";
        var journal = await PollAsync(async () => JsonNode.Parse(await admin.GetStringAsync(query, Ct))!["items"]!.AsArray() is { Count: count } items ? items : null,
            "every event written by HIS");

        // The journal reads what HIS wrote; the topic sends what the log carried: the same DTO, field for field (EVT §5, §8).
        var rest = journal.ToDictionary(e => Guid.Parse(e!["id"]!.GetValue<string>()), e => e!);
        delivered.Select(d => d.Item.Id).Order().ShouldBe(rest.Keys.Order());
        foreach (var (_, item) in delivered)
        {
            var liveDto = JsonNode.Parse(item.EventJson)!;
            JsonNode.DeepEquals(liveDto, rest[item.Id]).ShouldBeTrue($"live {liveDto.ToJsonString()}\nREST {rest[item.Id].ToJsonString()}");
        }
    }

    [Fact]
    public async Task X_HIS_PIP_C_001_HIS_consumers_resume_after_a_node_restart_without_loss_or_duplicates()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_HIS_PIP_C_001_HIS_consumers_resume_after_a_node_restart_without_loss_or_duplicates), Ct,
            new ContractNodeOptions { Seed = false });
        var (connection, devices) = await AlarmSteps.DevicesAsync(node, ("generic.binary-input", null));
        var input = devices[0];

        // Events in the log, then a crash before HIS can have written them all: no shutdown, no final acknowledgement.
        const int before = 400;
        await IngestAsync(node, [.. Enumerable.Range(0, before).Select(i => Changed(input, connection, i % 2 == 0))]);
        var writtenAtCrash = await CountAsync(node, input);
        await node.CrashAsync(Ct);
        await node.StartAgainAsync(Ct);

        // More events after the restart; then the durable consumers have resumed where they were acknowledged (HIS §4).
        const int after = 100;
        await IngestAsync(node, [.. Enumerable.Range(0, after).Select(i => Changed(input, connection, i % 2 == 0))]);
        await PollAsync(async () => await CountAsync(node, input) >= before + after ? string.Empty : null,
            $"every event written ({writtenAtCrash} of {before} before the crash)");
        var log = (await node.ReadLogAsync(Ct)).Count(r => r.Envelope.Kind == RecordKinds.Event && r.Envelope.Dev == input);
        log.ShouldBe(before + after);
        (await CountAsync(node, input)).ShouldBe(before + after, "no event written twice");
        (await node.ScalarAsync<long>("SELECT count(DISTINCT id) FROM wp_history.events WHERE entity_id = @device", Ct, ("device", input.Value))).ShouldBe(before + after);
    }

    private static async Task<T> PollAsync<T>(Func<Task<T?>> probe, string because)
        where T : class
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Container;
        while (true)
        {
            if (await probe() is { } found)
            {
                return found;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new ShouldAssertException($"Timed out waiting for {because}.");
            }

            await Task.Delay(TestTimeouts.PollInterval, TimeProvider.System, Ct);
        }
    }

    private static Task<long> CountAsync(ContractNode node, DeviceId device) =>
        node.ScalarAsync<long>("SELECT count(*) FROM wp_history.events WHERE entity_id = @device", Ct, ("device", device.Value));

    private static Observation Changed(DeviceId device, ConnectionId connection, bool value) => new()
    {
        Id = Guid.CreateVersion7(),
        Kind = ObservationKind.Event,
        Device = device,
        Event = _changed,
        Payload = new Dictionary<string, WpValue> { ["value"] = WpValue.Bool(value) },
        Connection = connection,
    };
}
