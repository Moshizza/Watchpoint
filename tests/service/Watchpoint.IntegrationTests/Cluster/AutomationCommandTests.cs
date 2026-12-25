using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Automations.Tests;
using Watchpoint.Commands.Contracts;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>An automation on one node of a real cluster, a device in a partition of the other one (spec AUT §7.3, CMD §6.2).</summary>
[Trait("layer", "I")]
[Trait("spec", "AUT")]
[Collection(SerialTiming.Name)]
public sealed class AutomationCommandTests
{
    private const long Mb = 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AUT_I_013_A_step_for_a_device_of_another_node_is_done_there_once()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);
        var name = Guid.NewGuid().ToString("N")[..8];
        var settings = ClusterTestNode.Settings("t" + name + "_");
        var pipeline = new PipelineOptions
        {
            SubjectPrefix = "t" + name,
            StreamPrefix = "T" + name + "_",
            Replicas = 3,
            MaxBytes = 64 * Mb,
            GlobalMaxBytes = 16 * Mb,
            MinStreamBytes = 8 * Mb,
            AllowInsecureRemote = true,
        };
        await using var a = await CommandClusterNode.StartAsync(nats.ClientUrl(0), settings, pipeline, provision: true);
        await using var b = await CommandClusterNode.StartAsync(nats.ClientUrl(1), settings, pipeline, provision: false);
        await Eventually.UntilAsync(() => a.Owned.Count > 0 && b.Owned.Count > 0 && a.Owned.Count + b.Owned.Count == Partitioning.PartitionCount,
            timeout: TimeSpan.FromSeconds(60), because: "the nodes share the partitions", ct: Ct);

        // The automations run on A only: the first door is its own, the second one belongs to B.
        using var site = new EngineSite();
        var (here, there) = (DoorOf(site, a), DoorOf(site, b));
        foreach (var node in new[] { a, b })
        {
            node.Harness.AddDoor(here);
            node.Harness.AddDoor(there);
            node.Harness.Authorizer.Allowed[site.Harness.Robot] = CommandConstraints.None;
        }

        site.Harness.Commands.OnRequest = r => a.Service.RequestAsync(r, Ct);
        var automation = await site.PublishAsync(d =>
        {
            JsonObject Open(string id, DeviceId door) => new()
            {
                ["id"] = id,
                ["type"] = "command",
                ["target"] = new JsonObject { ["deviceId"] = door.Value.ToString() },
                ["command"] = "openable.open",
                ["await"] = "accepted",
                ["timeout"] = "PT1M",
            };
            d["nodes"] = new JsonArray(Open("here", here), Open("there", there));
            d["edges"] = new JsonArray(new JsonObject { ["from"] = "here", ["to"] = "there" });
        });
        var services = a.Cluster.Services;
        var records = services.GetRequiredService<ILogRecordTypeRegistry>();
        AutomationRecords.Register(records);
        await using var engine = await EngineNode.CreateAsync(site, log: new NodeLog(services.GetRequiredService<IEventLogWriter>(), services.GetRequiredService<IEventLogReader>(),
            services.GetRequiredService<ILogConsumerFactory>(), services.GetRequiredService<IEventLogIdentity>(), records, TimeProvider.System));
        engine.TakeLease();

        var now = TimeProvider.System.UtcNowMs();
        var run = AutomationRunId.From(Guid.CreateVersion7(now));
        await services.GetRequiredService<IEventLogWriter>().AppendAsync([new LogEnvelope(run.Value, AutomationRecords.StartRequested, now, null, Partitioning.Of(here), here, null,
            RecordOrigin.System, new RecordCorrelation(AutomationRun: run), records.SerializeBody(AutomationRecords.StartRequested,
                new StartRequestedBody(automation, site.Harness.Store.Rows[automation.Value].Version, now, new Dictionary<string, WpValue> { ["device"] = WpValue.String(here.Value.ToString()) })))], Ct);
        RunFinishedBody? ended = null;
        await Eventually.UntilAsync(async () =>
        {
            ended = await services.GetRequiredService<IEventLogReader>().ReadGlobalAsync(LogStream.Aut, 1, Ct).Where(r => r.Envelope.Kind == AutomationRecords.RunFinished)
                .Select(r => r.BodyAs<RunFinishedBody>(records)).FirstOrDefaultAsync(Ct);
            return ended is not null;
        }, timeout: TimeSpan.FromSeconds(60), because: "the run ends", ct: Ct);

        (ended!.Status, ended.Error).ShouldBe((RunStatus.Succeeded, null));
        foreach (var door in new[] { here, there })
        {
            (await a.KindsAsync(door)).Count(k => k == CommandRecordKinds.Requested).ShouldBe(1);
        }

        var command = await services.GetRequiredService<IEventLogReader>().ReadPartitionAsync(Partitioning.Of(there), 1, Ct)
            .FirstAsync(r => r.Envelope.Dev == there && r.Envelope.Kind == CommandRecordKinds.Requested, Ct);
        command.Envelope.Corr.AutomationRun.ShouldBe(run);
        command.BodyAs<Command>(records).ClientCommandId.ShouldBe($"aut:{run.Value:N}:2");
    }

    private static DeviceId DoorOf(EngineSite site, CommandClusterNode node)
    {
        while (true)
        {
            var door = site.Harness.Registry.Add("ac.door", site.Harness.BuildingA);
            if (node.Owned.Contains(Partitioning.Of(door)))
            {
                return door;
            }
        }
    }
}
