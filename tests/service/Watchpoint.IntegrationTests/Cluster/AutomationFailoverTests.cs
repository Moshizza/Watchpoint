using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Automations.Tests;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>The automations of a real cluster (spec AUT §7, CLU §7): one node runs them, and another one goes on with its runs.</summary>
[Trait("layer", "I")]
[Trait("spec", "CLU")]
[Collection(SerialTiming.Name)]
public sealed class AutomationFailoverTests
{
    private const long Mb = 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_I_012_An_automation_run_that_waits_goes_on_on_the_new_owner()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct, partitionable: true);
        var id = Guid.NewGuid().ToString("N")[..8];
        var settings = ClusterTestNode.Settings("t" + id + "_");
        var pipeline = new PipelineOptions
        {
            SubjectPrefix = "t" + id,
            StreamPrefix = "T" + id + "_",
            Replicas = 3,
            MaxBytes = 64 * Mb,
            GlobalMaxBytes = 16 * Mb,
            MinStreamBytes = 8 * Mb,
            AllowInsecureRemote = true,
        };
        await using var clusterA = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, provisionStreams: true);
        await Eventually.UntilAsync(() => clusterA.OwnedPartitions.Count == Partitioning.PartitionCount, timeout: TimeSpan.FromSeconds(30), because: "A owns all", ct: Ct);

        using var site = new EngineSite();
        var doors = new Doors(site);
        var automation = await site.PublishAsync();
        await using var a = await Node.StartAsync(site, clusterA);
        await using var clusterB = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct);
        await using var b = await Node.StartAsync(site, clusterB);

        // The run sends its first command and waits for the doors. Both nodes know it, one runs it.
        doors.Nodes = [clusterA, clusterB];
        var run = await doors.RequestAsync(automation);
        await Eventually.UntilAsync(() => a.Engine.Store.Find(run)?.Sent is not null && b.Engine.Store.Find(run)?.Sent is not null, timeout: TimeSpan.FromSeconds(30), because: "it waits for the doors",
            ct: Ct);
        doors.Requests.Count.ShouldBe(1);

        // A is cut off. B takes the lease and the run, and the doors answer there.
        nats.Isolate(0);
        doors.Nodes = [clusterB];
        await Eventually.UntilAsync(() => clusterB.OwnedPartitions.Count == Partitioning.PartitionCount, timeout: TimeSpan.FromSeconds(60), because: "B owns all", ct: Ct);
        await Eventually.UntilAsync(() => b.Engine.Logs.WithEventId(2903).Any(), timeout: TimeSpan.FromSeconds(60), because: "B runs the automations", ct: Ct);
        b.Engine.Store.Find(run).ShouldNotBeNull("nobody answered yet").Next.ShouldBe("all");
        await doors.AnswerAsync();
        await Eventually.UntilAsync(() => doors.Requests.Count == 2, timeout: TimeSpan.FromSeconds(30), because: "the second step sends on B", ct: Ct);
        await doors.AnswerAsync();
        await Eventually.UntilAsync(() => b.Engine.Store.Find(run) is null, timeout: TimeSpan.FromSeconds(30), because: "the run ends on B", ct: Ct);

        // A comes back and reads the end; it did nothing meanwhile, and nothing was sent twice.
        nats.Isolate(0, cut: false);
        await Eventually.UntilAsync(() => a.Engine.Store.Find(run) is null, timeout: TimeSpan.FromSeconds(60), because: "A knows the end", ct: Ct);
        doors.Requests.Select(r => r.ClientCommandId).ShouldBe([$"aut:{run.Value:N}:1", $"aut:{run.Value:N}:2"]);
        var records = await clusterB.Services.GetRequiredService<IEventLogReader>().ReadGlobalAsync(LogStream.Aut, 1, Ct).Where(r => r.Envelope.Corr.AutomationRun == run)
            .Select(r => r.Envelope.Kind["automation.".Length..]).ToListAsync(Ct);
        records.ShouldBe(["runStarted", "stepStarted", "commandSent", "stepCompleted", "stepStarted", "commandSent", "stepCompleted", "runFinished"]);
    }

    /// <summary>The automations of a node, with the lease and the log of the cluster.</summary>
    private sealed class Node(EngineNode engine, AutomationService service) : IAsyncDisposable
    {
        public EngineNode Engine => engine;

        public static async Task<Node> StartAsync(EngineSite site, ClusterTestNode cluster)
        {
            var services = cluster.Services;
            var records = services.GetRequiredService<ILogRecordTypeRegistry>();
            AutomationRecords.Register(records);
            CommandRecordCodec.Register(records);
            CommandRecordCodec.RegisterGroups(records);
            await services.GetRequiredService<IPipelineLifecycle>().StartAsync(Ct);
            var engine = await EngineNode.CreateAsync(site, log: new NodeLog(services.GetRequiredService<IEventLogWriter>(), services.GetRequiredService<IEventLogReader>(),
                services.GetRequiredService<ILogConsumerFactory>(), services.GetRequiredService<IEventLogIdentity>(), records, TimeProvider.System));
            var service = engine.Service(services.GetRequiredService<ILeaseGate>());
            service.Begin();
            await service.StartAsync(Ct);
            return new Node(engine, service);
        }

        public async ValueTask DisposeAsync()
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
            await engine.DisposeAsync();
        }
    }

    /// <summary>The command service and the doors: records in the partitions, written by the node that owns them.</summary>
    private sealed class Doors
    {
        private readonly EngineSite _site;
        private readonly CommandRecordCodec _codec;
        private readonly List<Command> _waiting = [];

        public Doors(EngineSite site)
        {
            _site = site;
            _codec = new CommandRecordCodec(site.Harness.Records);
            site.Harness.Commands.OnRequest = TakeAsync;
        }

        public IReadOnlyList<ClusterTestNode> Nodes { get; set; } = [];

        public List<CommandRequest> Requests { get; } = [];

        public async Task<AutomationRunId> RequestAsync(AutomationId automation)
        {
            var now = TimeProvider.System.UtcNowMs();
            var run = AutomationRunId.From(Guid.CreateVersion7(now));
            var door = _site.Harness.DoorA1;
            await AppendAsync(new LogEnvelope(run.Value, AutomationRecords.StartRequested, now, null, Partitioning.Of(door), door, null, RecordOrigin.System, new RecordCorrelation(AutomationRun: run),
                _site.Harness.Records.SerializeBody(AutomationRecords.StartRequested, new StartRequestedBody(automation, _site.Harness.Store.Rows[automation.Value].Version, now,
                    new Dictionary<string, WpValue> { ["device"] = WpValue.String(door.Value.ToString()) }))));
            return run;
        }

        public async Task AnswerAsync()
        {
            foreach (var command in _waiting.ToList())
            {
                await AppendAsync(_codec.Envelope(CommandRecordKinds.Succeeded, command, new CommandSucceededBody(command.Id, 5), TimeProvider.System.UtcNowMs()));
                _waiting.Remove(command);
            }
        }

        private async Task<Result<CommandAccepted>> TakeAsync(CommandRequest request)
        {
            var id = CommandId.New();
            var group = request.Target is not CommandTargetSpec.Device;
            List<DeviceId> targets = group ? [_site.Harness.DoorA1, _site.Harness.DoorA2] : [((CommandTargetSpec.Device)request.Target).Id];
            foreach (var target in targets)
            {
                var command = new Command
                {
                    Id = group ? CommandId.New() : id,
                    ClientCommandId = group ? null : request.ClientCommandId,
                    GroupId = group ? id : null,
                    Target = target,
                    Path = request.Path,
                    Arguments = new Dictionary<string, WpValue>(),
                    Issuer = request.Issuer,
                    EffectiveRisk = Risk.Normal,
                    Priority = CommandPriority.Normal,
                    Timeout = TimeSpan.FromSeconds(10),
                    ExpiresAt = TimeProvider.System.GetUtcNow().AddMinutes(5),
                    State = CommandState.Requested,
                    RequestedAt = TimeProvider.System.UtcNowMs(),
                    Correlation = request.Correlation!,
                };
                await AppendAsync(_codec.Envelope(CommandRecordKinds.Requested, command, command, command.RequestedAt));
                _waiting.Add(command);
            }

            Requests.Add(request);
            return new CommandAccepted(id, group, CommandState.Queued, targets.Count);
        }

        private async Task AppendAsync(LogEnvelope record) =>
            await Nodes.First(n => n.Ownership.OwnsPartition(record.P)).Services.GetRequiredService<IEventLogWriter>().AppendAsync([record], Ct);
    }
}
