using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal;
using Watchpoint.Host.Modules;
using Watchpoint.Identity.Contracts;
using Watchpoint.IntegrationTests.Cluster;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Commands;

/// <summary>A request sent again with its client key, when the first command ended long ago and the node that knew it is gone (spec CMD §8.2, #916).</summary>
[Trait("layer", "I")]
[Trait("spec", "CMD")]
[Collection(SerialTiming.Name)]
public sealed class ClientKeyRestartTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CMD_I_025_After_a_restart_a_repeated_request_of_a_command_that_ended_long_ago_sends_nothing()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "cmd-i025", new NodeOptions(
            [new StateModule(), new CommandsModule()],
            new Dictionary<string, string?>(),
            services =>
            {
                services.TryAddSingleton<ICommandAuthorizer, CommandIntegrationTests.AllowAll>();
                services.TryAddSingleton<IStepUpValidator, CommandIntegrationTests.NoStepUp>();
            }), Ct);
        await CommandIntegrationTests.Diagnosed(node, async () =>
        {
            var (_, doors) = await CommandIntegrationTests.SimulatorAsync(node, new { profile = "office", doors = 1, areas = 1, zonesPerArea = 1, seed = 3, activity = "calm" });
            var issuer = new CommandIssuer.User(UserId.From(Guid.CreateVersion7()), SessionId.From(Guid.CreateVersion7()), ClientKind.Desktop, "ws-1");
            var request = new CommandRequest(new CommandTargetSpec.Device(doors[0]), CommandPath.FromTrusted("openable.open"), JsonDocument.Parse("{}").RootElement.Clone(), issuer,
                "integration test", null, "once", null, null, null, null);
            var first = await EndedLongAgoAsync(node.Services, node.Services.GetRequiredService<CommandValidator>(), request, doors[0]);

            await node.RestartAsync(Ct);

            var service = node.Services.GetRequiredService<ICommandService>();
            (await service.RequestAsync(request, Ct)).ShouldBeSuccess().Id.ShouldBe(first);
            (await service.RequestAsync(request with { Reason = "another" }, Ct)).Error.Code.Value.ShouldBe("commands.key_reused");
            (await node.ReadLogAsync(Ct)).Count(r => r.Envelope.Kind == CommandRecordKinds.Requested).ShouldBe(1);
        });
    }

    [Fact]
    public async Task CMD_I_026_A_node_that_started_later_and_takes_the_partition_over_sends_nothing_for_a_repeated_request()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);
        var (settings, pipeline) = CommandOperationTests.Setup();
        var a = await CommandOperationTests.Node.StartAsync(nats.Urls, settings, pipeline, provision: true);
        await using var stop = a;
        await Eventually.UntilAsync(() => a.Owned.Count == Partitioning.PartitionCount, timeout: TimeSpan.FromSeconds(60), because: "A owns all", ct: Ct);
        var request = a.Harness.Request(key: "once");
        var first = await EndedLongAgoAsync(a.Cluster.Services, a.Harness.Validator, request, a.Harness.Door);

        // B starts from the stored snapshot, in which the command is no more, and takes over from A.
        var stored = Stored(a.Cluster.Services);
        await using var b = await CommandOperationTests.Node.StartAsync(nats.Urls, settings, pipeline, provision: false, restore: services =>
        {
            ISnapshotParticipant commands = services.GetRequiredService<PendingCommandSnapshot>();
            foreach (var (partition, position) in stored)
            {
                commands.RestoreCheckpoint(partition, position);
            }
        });
        await a.DisposeAsync();
        await Eventually.UntilAsync(() => b.Owned.Count == Partitioning.PartitionCount, timeout: TimeSpan.FromSeconds(60), because: "B owns all", ct: Ct);

        (await b.Service.RequestAsync(request, Ct)).ShouldBeSuccess().Id.ShouldBe(first);
        (await b.Service.RequestAsync(request with { Reason = "another" }, Ct)).Error.Code.Value.ShouldBe("commands.key_reused");
        (await b.KindsAsync(b.Harness.Door)).Count(k => k == CommandRecordKinds.Requested).ShouldBe(1);
    }

    [Fact]
    public async Task CMD_I_027_A_node_that_gains_the_partition_before_it_has_read_the_keys_refuses_and_then_knows_them_all()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);
        var (settings, pipeline) = CommandOperationTests.Setup();
        await using var a = await CommandOperationTests.Node.StartAsync(nats.Urls, settings, pipeline, provision: true);
        await Eventually.UntilAsync(() => a.Owned.Count == Partitioning.PartitionCount, timeout: TimeSpan.FromSeconds(60), because: "A owns all", ct: Ct);
        var old = a.Harness.Request(key: "old");
        var first = await EndedLongAgoAsync(a.Cluster.Services, a.Harness.Validator, old, a.Harness.Door);
        var stored = Stored(a.Cluster.Services);
        await using var b = await CommandOperationTests.Node.StartAsync(nats.Urls, settings, pipeline, provision: false, restore: services =>
        {
            ISnapshotParticipant commands = services.GetRequiredService<PendingCommandSnapshot>();
            stored.ForEach(s => commands.RestoreCheckpoint(s.Partition, s.Position));
        }, readsKeys: false);

        // After the snapshot of B, and before B reads the keys.
        var between = a.Harness.Request(key: "between");
        var second = (await a.Service.RequestAsync(between, Ct)).ShouldBeSuccess().Id;
        await a.DisposeAsync();
        await Eventually.UntilAsync(() => b.Owned.Count == Partitioning.PartitionCount, timeout: TimeSpan.FromSeconds(60), because: "B owns all", ct: Ct);

        (await b.Service.RequestAsync(old, Ct)).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotTakenCode);
        (await b.Service.RequestAsync(b.Harness.Request(), Ct)).ShouldBeSuccess();
        await b.ReadKeysAsync();

        (await b.Service.RequestAsync(old, Ct)).ShouldBeSuccess().Id.ShouldBe(first);
        (await b.Service.RequestAsync(between, Ct)).ShouldBeSuccess().Id.ShouldBe(second);
        (await b.KindsAsync(b.Harness.Door)).Count(k => k == CommandRecordKinds.Requested).ShouldBe(3);
        b.Cluster.Logs.Entries.Count(e => e.EventId == 2449).ShouldBe(1, "what was followed is not read again");
    }

    /// <summary>A command of three hours ago, as its records say, that has left the working set and so the snapshots.</summary>
    private static async Task<CommandId> EndedLongAgoAsync(IServiceProvider services, CommandValidator validator, CommandRequest request, DeviceId target)
    {
        var at = TimeProvider.System.GetUtcNow() - TimeSpan.FromHours(3);
        var command = validator.Validate(request, CommandId.New(), target, at, null).Command.ShouldNotBeNull();
        var codec = services.GetRequiredService<CommandRecordCodec>();
        var partition = Partitioning.Of(target);
        await services.GetRequiredService<IPartitionDispatcher>().PostAsync(
            partition,
            context =>
            {
                context.Emit(codec.Envelope(CommandRecordKinds.Requested, command, command, at));
                context.Emit(codec.FirstState(command, at));
                context.Emit(codec.Envelope(CommandRecordKinds.Cancelled, command, new CommandByBody(command.Id, command.Issuer.Identity, command.Issuer), at));
                return ValueTask.CompletedTask;
            },
            Ct);
        var processor = services.GetRequiredService<CommandProcessor>();
        await Eventually.UntilAsync(
            () => processor.Directory.Find(command.Id, DateTimeOffset.MinValue) is not null && processor.Store(partition).Count == 0, timeout: TimeSpan.FromSeconds(30), because: "the command left the working set", ct: Ct);
        return command.Id;
    }

    private static List<(int Partition, long Position)> Stored(IServiceProvider services) =>
        [.. Enumerable.Range(0, Partitioning.PartitionCount).Select(p => (p, services.GetRequiredService<CommandProcessor>().Store(p).Sequence))];
}
