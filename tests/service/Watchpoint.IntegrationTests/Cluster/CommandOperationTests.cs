using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal;
using Watchpoint.Commands.Internal.Dispatch;
using Watchpoint.Commands.Internal.Groups;
using Watchpoint.Commands.Tests;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Pipeline.Internal.Log;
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
        var (settings, pipeline) = Setup();
        await using var a = await Node.StartAsync(nats.ClientUrl(0), settings, pipeline, provision: true);
        await using var b = await Node.StartAsync(nats.ClientUrl(1), settings, pipeline, provision: false, broker: ForgetfulBroker.Over);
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
        // What A did is in the log: B does not do it again, although its first look into the log finds nothing.
        (await b.Service.CancelAsync(first.Id, b.Harness.User(), Ct, cancel)).ShouldBeSuccess();

        foreach (var door in there.Concat(here))
        {
            var kinds = await b.KindsAsync(door);
            kinds.Count(k => k == CommandRecordKinds.Requested).ShouldBe(1, door.ToString());
            kinds.Count(k => k == CommandRecordKinds.Queued).ShouldBe(1);
            kinds.Count(k => k == CommandRecordKinds.Cancelled).ShouldBe(door == there[0] ? 1 : 0);
        }
    }

    [Fact]
    public async Task CMD_I_022_The_node_with_the_connection_sends_every_command_once_and_the_next_one_goes_on_with_a_new_token()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct, partitionable: true);
        var (settings, pipeline) = Setup();
        await using var a = await Node.StartAsync(nats.ClientUrl(0), settings, pipeline, provision: true, dispatch: true);
        await using var b = await Node.StartAsync(nats.ClientUrl(1), settings, pipeline, provision: false, dispatch: true);
        await Eventually.UntilAsync(
            () => a.Owned.Count > 0 && b.Owned.Count > 0 && a.Owned.Count + b.Owned.Count == Partitioning.PartitionCount && a.HasConnection != b.HasConnection,
            timeout: TimeSpan.FromSeconds(60), because: "the nodes share the partitions, one has the connection", ct: Ct);
        var (sender, other) = a.HasConnection ? (a, b) : (b, a);
        var devices = Enumerable.Range(1, 2_000).Select(i => TestIds.Device(i)).DistinctBy(Partitioning.Of).ToList();
        var (ofSender, ofOther) = (sender.Owned, other.Owned);
        var doors = devices.Where(d => ofSender.Contains(Partitioning.Of(d))).Take(3).Concat(devices.Where(d => ofOther.Contains(Partitioning.Of(d))).Take(4)).ToList();
        foreach (var door in doors)
        {
            a.Harness.AddDoor(door);
            b.Harness.AddDoor(door);
        }

        sender.Harness.Channel.Handler = _ => ConnectorCommandResult.Succeeded();
        var ids = new List<CommandId>();
        foreach (var door in doors)
        {
            ids.Add((await other.Service.RequestAsync(other.Harness.Request(target: door), Ct)).ShouldBeSuccess().Id);
        }

        await Eventually.UntilAsync(() => ids.TrueForAll(id => other.StateOf(id) == CommandState.Succeeded), timeout: TimeSpan.FromSeconds(30), because: "all are done", ct: Ct);
        sender.Harness.Channel.Calls.Select(c => c.CommandId).ShouldBe(ids.Select(i => i.Value), ignoreOrder: true);
        other.Harness.Channel.Calls.ShouldBeEmpty();
        var token = sender.Harness.Channel.Fences.Distinct().ShouldHaveSingleItem().ShouldNotBeNull();

        // One is out and one waits when the node with the connection is cut off.
        sender.Harness.Channel.Handler = null;
        var last = doors[^1];
        var sent = (await other.Service.RequestAsync(other.Harness.Request(target: last), Ct)).ShouldBeSuccess().Id;
        await Eventually.UntilAsync(() => sender.Harness.Channel.Calls.Count > ids.Count, timeout: TimeSpan.FromSeconds(30), ct: Ct);
        var waiting = (await other.Service.RequestAsync(other.Harness.Request(target: last), Ct)).ShouldBeSuccess().Id;
        other.Harness.Channel.Handler = _ => ConnectorCommandResult.Succeeded();
        nats.Isolate(ReferenceEquals(sender, a) ? 0 : 1);
        await Eventually.UntilAsync(() => other.StateOf(sent) == CommandState.Succeeded && other.StateOf(waiting) == CommandState.Succeeded,
            timeout: TimeSpan.FromSeconds(60), because: "the other node has the connection now", ct: Ct);
        other.Harness.Channel.Calls.Select(c => c.CommandId).ShouldBe([sent.Value, waiting.Value], ignoreOrder: true);
        other.Harness.Channel.Fences.ShouldAllBe(f => f > token);
        sender.Harness.Channel.Calls.Count.ShouldBe(ids.Count + 1, "the node that is cut off sends nothing more");

        foreach (var door in doors)
        {
            (await other.KindsAsync(door)).Count(k => k == CommandRecordKinds.Dispatched).ShouldBe(door == last ? 4 : 1, door.ToString());
        }
    }

    [Fact]
    public async Task CMD_I_023_Another_node_knows_a_group_finishes_it_when_its_node_is_gone_and_a_node_that_starts_later_finds_it()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct, partitionable: true);
        var (settings, pipeline) = Setup();
        await using var a = await Node.StartAsync(nats.ClientUrl(0), settings, pipeline, provision: true, dispatch: true);
        await using var b = await Node.StartAsync(nats.ClientUrl(1), settings, pipeline, provision: false, dispatch: true);
        await Eventually.UntilAsync(
            () => a.Owned.Count > 0 && b.Owned.Count > 0 && a.Owned.Count + b.Owned.Count == Partitioning.PartitionCount && a.HasConnection != b.HasConnection,
            timeout: TimeSpan.FromSeconds(60), because: "the nodes share the partitions, one has the connection", ct: Ct);
        var (sender, other) = a.HasConnection ? (a, b) : (b, a);
        var devices = Enumerable.Range(1, 2_000).Select(i => TestIds.Device(i)).DistinctBy(Partitioning.Of).ToList();
        var (ofSender, ofOther) = (sender.Owned, other.Owned);
        List<DeviceId> doors = [.. devices.Where(d => ofSender.Contains(Partitioning.Of(d))).Take(3), .. devices.Where(d => ofOther.Contains(Partitioning.Of(d))).Take(3)];
        foreach (var door in doors)
        {
            a.Harness.AddDoor(door);
            b.Harness.AddDoor(door);
        }

        // One door is busy, so its child waits; the last one is out of use, and its child is refused.
        a.Harness.AddDoor(doors[^1], enabled: false);
        b.Harness.AddDoor(doors[^1], enabled: false);
        (await sender.Service.RequestAsync(sender.Harness.Request(target: doors[0]), Ct)).ShouldBeSuccess();
        await Eventually.UntilAsync(() => sender.Harness.Channel.Calls.Count == 1, timeout: TimeSpan.FromSeconds(30), ct: Ct);
        sender.Harness.Channel.Handler = _ => ConnectorCommandResult.Succeeded();
        var group = (await sender.Service.RequestAsync(sender.Harness.Request(reason: "drill", path: CommandsHarness.TamperTest) with { Target = new CommandTargetSpec.Devices(doors) }, Ct)).ShouldBeSuccess().Id;

        // The other node shows it as the one that took the request.
        await Eventually.UntilAsync(() => other.Service.GetGroup(group) is { IsSuccess: true, Value.Counters: { Succeeded: 4, Rejected: 1, Pending: 1 } },
            timeout: TimeSpan.FromSeconds(30), because: "the other node counts the children", ct: Ct);
        await Eventually.UntilAsync(() => Same(sender, other, group), timeout: TimeSpan.FromSeconds(30), because: "both show the same", ct: Ct);

        // Its node is gone: the other one sends the rest and writes the end.
        other.Harness.Channel.Handler = _ => ConnectorCommandResult.Succeeded();
        nats.Isolate(ReferenceEquals(sender, a) ? 0 : 1);
        await Eventually.UntilAsync(() => other.Service.GetGroup(group).ShouldBeSuccess().CompletedAt is not null,
            timeout: TimeSpan.FromSeconds(60), because: "the group ends", ct: Ct);
        await Eventually.UntilAsync(async () => await other.GroupEndsAsync() == 1, timeout: TimeSpan.FromSeconds(60), because: "its end is in the log", ct: Ct);

        // A node that starts now has the whole group, also the children that ended before.
        await using var later = await Node.StartAsync(nats.ClientUrl(2), settings, pipeline, provision: false);
        await Eventually.UntilAsync(() => later.Service.GetGroup(group).IsSuccess && Same(other, later, group),
            timeout: TimeSpan.FromSeconds(60), because: "the new node finds the group", ct: Ct);
        later.Service.GetGroup(group).Value.Counters.ShouldBe(new CommandGroupCounters(6, 5, 0, 0, 0, 0, 1, 0));
        (await later.GroupEndsAsync()).ShouldBe(1);

        static bool Same(Node x, Node y, CommandId group)
        {
            var (first, second) = (x.Service.GetGroup(group).ShouldBeSuccess(), y.Service.GetGroup(group).ShouldBeSuccess());
            return first.Counters == second.Counters && first.CompletedAt == second.CompletedAt && first.Children.SequenceEqual(second.Children);
        }
    }

    [Fact]
    public async Task CMD_I_024_The_commands_a_node_did_not_ask_for_any_more_end_once_and_are_not_sent()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);
        var (settings, pipeline) = Setup();
        await using var a = await Node.StartAsync(nats.ClientUrl(0), settings, pipeline, provision: true, dispatch: true);
        await using var b = await Node.StartAsync(nats.ClientUrl(1), settings, pipeline, provision: false, dispatch: true);
        await Eventually.UntilAsync(
            () => a.Owned.Count > 0 && b.Owned.Count > 0 && a.Owned.Count + b.Owned.Count == Partitioning.PartitionCount && a.HasConnection != b.HasConnection,
            timeout: TimeSpan.FromSeconds(60), because: "the nodes share the partitions, one has the connection", ct: Ct);
        var devices = Enumerable.Range(1, 2_000).Select(i => TestIds.Device(i)).DistinctBy(Partitioning.Of).ToList();
        var (ofA, ofB) = (a.Owned, b.Owned);
        List<DeviceId> doors = [.. devices.Where(d => ofA.Contains(Partitioning.Of(d))).Take(3), .. devices.Where(d => ofB.Contains(Partitioning.Of(d))).Take(3)];
        foreach (var node in new[] { a, b })
        {
            doors.ForEach(d => node.Harness.AddDoor(d));
            node.Harness.Channel.Handler = _ => ConnectorCommandResult.Succeeded();
        }

        // A node records the group six minutes ago and is gone at once.
        var group = CommandId.New();
        var now = TimeProvider.System.GetUtcNow();
        await using (var gone = a.NewGroups())
        {
            var request = a.Harness.Request(reason: "drill", path: CommandsHarness.TamperTest) with { Target = new CommandTargetSpec.Devices(doors) };
            await gone.BeginAsync(new GroupRequest(group, request, doors, now.AddMinutes(-6), null, ExpiresAt: now.AddMinutes(-1)), Ct);
        }

        // Both look at the same time, again and again.
        await Eventually.UntilAsync(
            async () =>
            {
                await Task.WhenAll(a.CheckMissingAsync(), b.CheckMissingAsync());
                return a.Service.GetGroup(group) is { IsSuccess: true, Value.CompletedAt: not null } && b.Service.GetGroup(group) is { IsSuccess: true, Value.CompletedAt: not null };
            },
            timeout: TimeSpan.FromSeconds(60), because: "the group ends on both nodes", ct: Ct);

        b.Service.GetGroup(group).Value.Counters.ShouldBe(new CommandGroupCounters(6, 0, 6, 0, 0, 0, 0, 0));
        foreach (var door in doors)
        {
            (await a.KindsAsync(door)).ShouldBe([CommandRecordKinds.Requested, CommandRecordKinds.Queued, CommandRecordKinds.Expired]);
        }

        a.Harness.Channel.Calls.Concat(b.Harness.Channel.Calls).ShouldBeEmpty();
        await Eventually.UntilAsync(async () => await a.GroupEndsAsync() == 1, timeout: TimeSpan.FromSeconds(30), because: "its end is in the log once", ct: Ct);
    }

    internal static (Dictionary<string, string?> Settings, PipelineOptions Pipeline) Setup()
    {
        var name = Guid.NewGuid().ToString("N")[..8];
        return (ClusterTestNode.Settings("t" + name + "_"), new PipelineOptions
        {
            SubjectPrefix = "t" + name,
            StreamPrefix = "T" + name + "_",
            Replicas = 3,
            MaxBytes = 64 * Mb,
            GlobalMaxBytes = 16 * Mb,
            MinStreamBytes = 8 * Mb,
            AllowInsecureRemote = true,
        });
    }

    /// <summary>The pipeline and the commands of a node; the connector is a fake.</summary>
    internal sealed class Node : IAsyncDisposable
    {
        private readonly ClusterTestNode _cluster;
        private readonly CommandDispatch? _dispatch;
        private readonly GroupFollower _groups;
        private readonly ClientKeyReader _keys;
        private bool _disposed;

        private Node(ClusterTestNode cluster, bool dispatch)
        {
            _cluster = cluster;
            var services = cluster.Services;
            _groups = services.GetRequiredService<GroupFollower>();
            _keys = services.GetRequiredService<ClientKeyReader>();
            Service = new CommandService(Harness.Validator, services.GetRequiredService<CommandProcessor>(), services.GetRequiredService<CommandDirectory>(),
                services.GetRequiredService<IPartitionOperations>(), services.GetRequiredService<CommandWaiters>(), Harness.Registry, Harness.Types, CommandsHarness.Values,
                Harness.Authorizer, Harness.StepUpGuard, TimeProvider.System, Harness.Metrics, services.GetRequiredService<GroupCommandCoordinator>(),
                services.GetRequiredService<GroupClientKeys>(),
                new CommandRights(Harness.Authorizer, Harness.Registry, Harness.Types), Harness.AuditTrail);
            if (dispatch)
            {
                var waiters = services.GetRequiredService<CommandWaiters>();
                _dispatch = new CommandDispatch(
                    new DispatchServices(services.GetRequiredService<CommandProcessor>(),
                        new PipelineCommandPartitions(services.GetRequiredService<IPartitionDispatcher>(), waiters), services.GetRequiredService<IPartitionOperations>(),
                        waiters, services.GetRequiredService<CommandRecordCodec>(), Harness.Channel, Harness.Connections, Harness.Registry, Harness.Types, Harness.Options,
                        TimeProvider.System, services.GetRequiredService<ILogger<CommandDispatch>>(),
                        new CommandRights(Harness.Authorizer, Harness.Registry, Harness.Types), Harness.Authorizer, Harness.AuditTrail, cluster.Ownership),
                    Harness.Types, Harness.Metrics);
                cluster.Ownership.DeclareConnections([Harness.Connection]);
            }
        }

        public ClusterTestNode Cluster => _cluster;

        public CommandsHarness Harness { get; } = new();

        public CommandService Service { get; }

        public IReadOnlySet<int> Owned => _cluster.OwnedPartitions;

        public bool HasConnection => _cluster.Ownership.OwnsConnection(Harness.Connection);

        public static async Task<Node> StartAsync(
            string url, IReadOnlyDictionary<string, string?> settings, PipelineOptions pipeline, bool provision, bool dispatch = false, Func<ILogBroker, ILogBroker>? broker = null,
            Action<IServiceProvider>? restore = null, bool readsKeys = true)
        {
            var node = new Node(await ClusterTestNode.StartAsync(url, settings, pipeline, Ct, provision, Register, broker), dispatch);
            restore?.Invoke(node._cluster.Services);
            if (readsKeys)
            {
                await node._keys.StartAsync(Ct);
            }

            await node._cluster.Services.GetRequiredService<IPipelineLifecycle>().StartAsync(Ct);
            await node._groups.StartAsync(Ct);
            return node;
        }

        /// <summary>The groups as another node would record them.</summary>
        public GroupCommandCoordinator NewGroups() => ActivatorUtilities.CreateInstance<GroupCommandCoordinator>(_cluster.Services);

        public Task CheckMissingAsync() => new MissingChildren(
            _cluster.Services.GetRequiredService<GroupCommandCoordinator>(), Service, TimeProvider.System, _cluster.Services.GetRequiredService<ILogger<MissingChildren>>()).CheckAsync();

        /// <summary>How often the log says that a group ended.</summary>
        public async Task<int> GroupEndsAsync()
        {
            var reader = _cluster.Services.GetRequiredService<IEventLogReader>();
            var end = (await reader.GetEndAsync(LogStream.Sys, Ct))?.LastSequence ?? 0;
            var ends = 0;
            await foreach (var batch in _cluster.Services.GetRequiredService<ILogConsumerFactory>()
                .FollowAsync(LogStream.Sys, [CommandGroupRecordKinds.Completed], 1, 100, TimeSpan.FromMilliseconds(200), Ct))
            {
                ends += batch.Records.Count;
                if (batch.Position >= end)
                {
                    break;
                }
            }

            return ends;
        }

        /// <summary>Lets the node read the client keys (<c>readsKeys: false</c>).</summary>
        public Task ReadKeysAsync() => _keys.StartAsync(Ct);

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
            if (_disposed)
            {
                return; // a test stopped it
            }

            _disposed = true;
            if (_dispatch is not null)
            {
                await _dispatch.DisposeAsync();
            }

            await _keys.StopAsync(CancellationToken.None);
            await _groups.StopAsync(CancellationToken.None);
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
            services.AddSingleton<PendingCommandSnapshot>();
            services.AddSingleton<ICommandSysRecords, LogSysRecords>();
            services.AddSingleton<GroupCommandCoordinator>();
            services.AddSingleton<GroupFollower>();
            services.AddSingleton<GroupClientKeys>();
            services.AddSingleton<ClientKeyReader>();
            services.AddSingleton<IPartitionSubscriber, CommandSubscriber>();
            services.AddSingleton<IPartitionOperationHandler, CommandOperationHandler>();
            services.AddSingleton<IPartitionOperationHandler, DispatchOperationHandler>();
        }
    }
}
