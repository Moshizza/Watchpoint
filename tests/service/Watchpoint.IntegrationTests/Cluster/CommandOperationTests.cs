using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal;
using Watchpoint.Commands.Internal.Groups;
using Watchpoint.Commands.Tests;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>What people ask of devices on two nodes of a real cluster that share the partitions (spec CMD §6.2, CLU §7).</summary>
[Trait("layer", "I")]
[Trait("spec", "CMD")]
[Collection(SerialTiming.Name)]
public sealed class CommandOperationTests
{
    private const long Mb = 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CMD_I_021_What_is_asked_on_one_node_is_done_once_by_the_owner_also_when_the_owner_changes()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct, partitionable: true);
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
        await using var a = await Node.StartAsync(nats.ClientUrl(0), settings, pipeline, provision: true);
        await using var b = await Node.StartAsync(nats.ClientUrl(1), settings, pipeline, provision: false);
        await Eventually.UntilAsync(() => a.Owned.Count > 0 && b.Owned.Count > 0 && a.Owned.Count + b.Owned.Count == Partitioning.PartitionCount,
            timeout: TimeSpan.FromSeconds(60), because: "the nodes share the partitions", ct: Ct);
        var devices = Enumerable.Range(1, 2_000).Select(i => TestIds.Device(i)).ToList();
        var (ofA, ofB) = (a.Owned, b.Owned);
        var there = devices.Where(d => ofA.Contains(Partitioning.Of(d))).DistinctBy(Partitioning.Of).Take(6).ToList();
        var here = devices.Where(d => ofB.Contains(Partitioning.Of(d))).DistinctBy(Partitioning.Of).Take(4).ToList();
        foreach (var door in there.Concat(here))
        {
            a.Harness.AddDoor(door);
            b.Harness.AddDoor(door);
        }

        // The person is signed in on B; A runs the partition.
        var first = (await b.Service.RequestAsync(b.Harness.Request(target: there[0]), Ct)).ShouldBeSuccess();
        (b.StateOf(first.Id), a.StateOf(first.Id)).ShouldBe((CommandState.Queued, CommandState.Queued));
        var cancel = Guid.NewGuid();
        (await b.Service.CancelAsync(first.Id, b.Harness.User(), Ct, cancel)).ShouldBeSuccess();
        b.StateOf(first.Id).ShouldBe(CommandState.Cancelled);
        (await b.Service.CancelAsync(first.Id, b.Harness.User(), Ct, cancel)).ShouldBeSuccess();

        // One request that reached both nodes.
        var both = await Task.WhenAll(
            a.Service.RequestAsync(a.Harness.Request(target: there[1], key: "both"), Ct),
            b.Service.RequestAsync(b.Harness.Request(target: there[1], key: "both"), Ct));
        both[0].ShouldBeSuccess().Id.ShouldBe(both[1].ShouldBeSuccess().Id);

        // A is cut off: B says that it is not confirmed, and answers a group for the partitions that have an owner.
        nats.Isolate(0);
        var late = b.Harness.Request(target: there[2], key: "late");
        (await b.Service.RequestAsync(late, Ct)).Error.Code.Value.ShouldBeOneOf(PipelineErrors.OperationNotConfirmedCode, PipelineErrors.OperationNotTakenCode);
        DeviceId[] doors = [.. there.Skip(3), .. here];
        var group = (await b.Service.RequestAsync(b.Harness.Request(reason: "drill") with { Target = new CommandTargetSpec.Devices(doors) }, Ct)).ShouldBeSuccess();

        // The next owner does the rest, each once.
        await Eventually.UntilAsync(() => b.Owned.Count == Partitioning.PartitionCount, timeout: TimeSpan.FromSeconds(60), because: "B owns all", ct: Ct);
        await Eventually.UntilAsync(async () => (await b.Service.RequestAsync(late, Ct)).IsSuccess, timeout: TimeSpan.FromSeconds(30), because: "B does it", ct: Ct);
        await Eventually.UntilAsync(() => b.Service.GetGroup(group.Id).ShouldBeSuccess().Children.All(c => c.CommandId is not null),
            timeout: TimeSpan.FromSeconds(30), because: "every device of the group has its command", ct: Ct);
        (await b.Service.CancelAsync(first.Id, b.Harness.User(), Ct, cancel)).ShouldBeSuccess();

        foreach (var door in there.Concat(here))
        {
            var kinds = await b.KindsAsync(door);
            kinds.Count(k => k == CommandRecordKinds.Requested).ShouldBe(1, door.ToString());
            kinds.Count(k => k == CommandRecordKinds.Queued).ShouldBe(1);
            kinds.Count(k => k == CommandRecordKinds.Cancelled).ShouldBe(door == there[0] ? 1 : 0);
        }
    }

    /// <summary>The pipeline and the commands of a node, without the dispatch.</summary>
    private sealed class Node : IAsyncDisposable
    {
        private readonly ClusterTestNode _cluster;

        private Node(ClusterTestNode cluster)
        {
            _cluster = cluster;
            var services = cluster.Services;
            var registry = services.GetRequiredService<ILogRecordTypeRegistry>();
            Service = new CommandService(Harness.Validator, services.GetRequiredService<CommandProcessor>(), services.GetRequiredService<CommandDirectory>(),
                services.GetRequiredService<IPartitionOperations>(), services.GetRequiredService<CommandWaiters>(), Harness.Registry, Harness.Types, CommandsHarness.Values,
                Harness.Authorizer, Harness.StepUpGuard, TimeProvider.System, Harness.Metrics, Harness.Groups,
                new GroupClientKeys(Harness.Sys, registry, Harness.Options, TimeProvider.System),
                new CommandRights(Harness.Authorizer, Harness.Registry, Harness.Types), Harness.AuditTrail);
        }

        public CommandsHarness Harness { get; } = new();

        public CommandService Service { get; }

        public IReadOnlySet<int> Owned => _cluster.OwnedPartitions;

        public static async Task<Node> StartAsync(string url, IReadOnlyDictionary<string, string?> settings, PipelineOptions pipeline, bool provision)
        {
            var node = new Node(await ClusterTestNode.StartAsync(url, settings, pipeline, Ct, provision, Register));
            await node._cluster.Services.GetRequiredService<IPipelineLifecycle>().StartAsync(Ct);
            return node;
        }

        public CommandState StateOf(CommandId id) => Service.Get(id).ShouldBeSuccess().State;

        /// <summary>The kinds of the records of a device in the log.</summary>
        public async Task<IReadOnlyList<string>> KindsAsync(DeviceId device)
        {
            var kinds = new List<string>();
            await foreach (var record in _cluster.Services.GetRequiredService<IEventLogReader>().ReadPartitionAsync(Partitioning.Of(device), 1, Ct))
            {
                if (record.Envelope.Dev == device)
                {
                    kinds.Add(record.Envelope.Kind);
                }
            }

            return kinds;
        }

        public async ValueTask DisposeAsync()
        {
            await Harness.DisposeAsync();
            await _cluster.DisposeAsync();
        }

        private static void Register(IServiceCollection services)
        {
            services.AddSingleton(new CommandsOptions());
            services.AddSingleton<CommandDirectory>();
            services.AddSingleton<CommandRecordCodec>();
            services.AddSingleton<CommandWaiters>();
            services.AddSingleton(_ => new CommandMetrics());
            services.AddSingleton<CommandProcessor>();
            services.AddSingleton<IPartitionSubscriber, CommandSubscriber>();
            services.AddSingleton<IPartitionOperationHandler, CommandOperationHandler>();
        }
    }
}
