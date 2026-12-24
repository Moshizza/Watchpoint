using System.Text.Json;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal;
using Watchpoint.Commands.Internal.Live;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Identity;
using Watchpoint.Testing.Live;
using Xunit;

namespace Watchpoint.Commands.Tests;

/// <summary>The <c>commands</c>, <c>approvals</c> and <c>commandGroups</c> topics lose no update (spec API §8.4; T1.25e).</summary>
[Trait("layer", "U")]
[Trait("spec", "API")]
public sealed class LiveOrderTests : IDisposable
{
    private readonly CommandsHarness _h = new();
    private readonly FakeUserNames _names = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task API_U_065_A_command_changing_during_the_snapshot_is_shown_as_it_is_now()
    {
        var command = _h.Command((await _h.AcceptAsync(_h.Request())).Id);
        var client = new LiveClientModel(i => ((CommandLiveItem)i).Id.ToString());

        using var held = client.HoldNextSnapshot();
        var starting = StartingAsync(new CommandsTopic(_h.Directory, _names, _h.Time), _h.Operator, client, """{"mine":true}""");
        await held.ReachedAsync();
        _h.Directory.Publish(command with { State = CommandState.Succeeded });
        held.Release();
        await using var subscription = await starting;

        await Eventually.UntilAsync(() => client.DeltaSizes.Count == 1, ct: Ct);
        client.View.Values.Cast<CommandLiveItem>().Single().State.ShouldBe("succeeded", StringCompareShould.IgnoreCase);
    }

    [Fact]
    public async Task API_U_065_A_command_approved_during_the_snapshot_leaves_the_approvals()
    {
        var command = _h.Command((await _h.AcceptAsync(_h.Request())).Id) with { State = CommandState.AwaitingApproval };
        _h.Directory.Publish(command);
        var client = new LiveClientModel(i => ((CommandLiveItem)i).Id.ToString());

        using var held = client.HoldNextSnapshot();
        var starting = StartingAsync(new ApprovalsTopic(_h.Directory, _h.Authorizer, _names, _h.Time), _h.Supervisor, client, "{}");
        await held.ReachedAsync();
        _h.Directory.Publish(command with { State = CommandState.Queued });
        held.Release();
        await using var subscription = await starting;

        await Eventually.UntilAsync(() => client.DeltaSizes.Count == 1, ct: Ct);
        client.View.Values.Cast<CommandLiveItem>().Single().State.ShouldBe("queued", StringCompareShould.IgnoreCase);
    }

    [Fact]
    public async Task API_U_065_A_group_progressing_during_the_snapshot_is_shown_as_it_is_now()
    {
        var doors = new[] { _h.AddDoor(TestIds.Device(501)), _h.AddDoor(TestIds.Device(502)) };
        var group = (await _h.AcceptAsync(_h.Request() with { Target = new CommandTargetSpec.Devices(doors) })).Id;
        _h.Time.Advance(TimeSpan.FromSeconds(1));
        var child = _h.Directory.All(_h.Time.GetUtcNow()).First(c => c.GroupId == group);
        var client = new LiveClientModel(i => ((CommandGroupLiveItem)i).Id.ToString());

        using var held = client.HoldNextSnapshot();
        var starting = StartingAsync(new CommandGroupsTopic(_h.Groups, _names), _h.Operator, client, $$"""{"ids":["{{group.Value}}"]}""");
        await held.ReachedAsync();
        _h.Groups.Changed(child with { State = CommandState.Failed });
        held.Release();
        await using var subscription = await starting;

        await Eventually.UntilAsync(() => client.DeltaSizes.Count == 1, ct: Ct);
        client.View.Values.Cast<CommandGroupLiveItem>().Single().Failed.ShouldBe(1);
    }

    [Fact]
    public async Task API_U_068_A_right_taken_away_stops_the_commands_of_others_already_queued()
    {
        var command = _h.Command((await _h.AcceptAsync(_h.Request())).Id);
        var viewer = new User(_h.Supervisor);
        var client = new LiveClientModel(i => ((CommandLiveItem)i).Id.ToString());
        await using var subscription = (await new CommandsTopic(_h.Directory, _names, _h.Time).CreateAsync(viewer, JsonDocument.Parse("""{"all":true}""").RootElement, null, client, Ct)).Value;
        await subscription.StartAsync(Ct);

        using var held = client.HoldNextDelta();
        _h.Directory.Publish(command with { State = CommandState.Dispatched });
        await held.ReachedAsync();
        _h.Directory.Publish(command with { State = CommandState.Succeeded });
        viewer.Allowed = false;
        held.Release();

        await subscription.SettledAsync();
        client.DeltaSizes.Count.ShouldBe(1);
        await subscription.ResyncAsync("rightsChanged", Ct);
        client.View.ShouldBeEmpty();
    }

    [Fact]
    public async Task CMD_U_081_Commands_restored_by_a_recovery_reach_the_open_lists()
    {
        // This node: one command in the stored snapshot, one only in the log after it.
        var partition = Partitioning.Of(_h.Door);
        var stored = (await _h.AcceptAsync(_h.Request())).Id;
        var (items, _) = new PendingCommandSnapshot(_h.Processor, _h.Time).Collect(partition);
        var checkpoint = _h.Processor.Store(partition).Sequence;
        var logged = (await _h.AcceptAsync(_h.Request())).Id;

        // The node that takes over, with both lists open.
        using var other = new CommandsHarness();
        var commands = new LiveClientModel(i => ((CommandLiveItem)i).Id.ToString());
        var approvals = new LiveClientModel(i => ((CommandLiveItem)i).Id.ToString());
        await using var ofCommands = await StartingAsync(new CommandsTopic(other.Directory, _names, other.Time), _h.Operator, commands, """{"mine":true}""");
        await using var ofApprovals = await StartingAsync(new ApprovalsTopic(other.Directory, other.Authorizer, _names, other.Time), _h.Supervisor, approvals, "{}");
        var waiting = _h.Command(stored) with { Id = CommandId.New(), State = CommandState.AwaitingApproval };

        new PendingCommandSnapshot(other.Processor, other.Time).Restore(partition, items);
        other.Processor.Restore(partition, [waiting], other.Time.GetUtcNow());
        other.Processor.OnRecords(partition, [.. _h.Log.Where(r => r.Sequence > checkpoint && r.Envelope.P == partition)], recovering: true);

        await ofCommands.SettledAsync();
        await ofApprovals.SettledAsync();
        commands.View.Keys.ShouldBe([stored.Value.ToString(), logged.Value.ToString(), waiting.Id.Value.ToString()], ignoreOrder: true);
        commands.Shown<CommandLiveItem>(logged.Value.ToString())!.State.ShouldBe(_h.Command(logged).State.ToString(), StringCompareShould.IgnoreCase);
        approvals.View.Keys.ShouldBe([waiting.Id.Value.ToString()]);
    }

    [Fact]
    public async Task CMD_U_081_A_replayed_child_moves_the_group_in_the_open_list()
    {
        var doors = new[] { _h.AddDoor(TestIds.Device(501)), _h.AddDoor(TestIds.Device(502)) };
        var group = (await _h.AcceptAsync(_h.Request() with { Target = new CommandTargetSpec.Devices(doors) })).Id;
        _h.Time.Advance(TimeSpan.FromSeconds(1));
        var child = _h.Directory.All(_h.Time.GetUtcNow()).First(c => c.GroupId == group);
        var partition = Partitioning.Of(child.Target);
        var client = new LiveClientModel(i => ((CommandGroupLiveItem)i).Id.ToString());
        await using var subscription = await StartingAsync(new CommandGroupsTopic(_h.Groups, _names), _h.Operator, client, $$"""{"ids":["{{group.Value}}"]}""");

        // Another node cancelled the child while it owned the partition; this node replays the record.
        var last = _h.RecordsOf(child.Id)[^1];
        var cancelled = _h.Codec.Envelope(CommandRecordKinds.Cancelled, child, new CommandByBody(child.Id, _h.Operator), _h.Time.GetUtcNow());
        _h.Processor.OnRecords(partition, [last with { Sequence = _h.Log[^1].Sequence + 1, Envelope = cancelled }], recovering: true);

        await subscription.SettledAsync();
        client.View.Values.Cast<CommandGroupLiveItem>().Single().Failed.ShouldBe(1);
    }

    [Fact]
    public async Task CMD_U_084_A_command_and_a_group_carry_the_names_of_who_acted_on_them()
    {
        _names.Set(_h.Operator, "Olga Operator");
        _names.Set(_h.Supervisor, "Sam Supervisor");
        var command = _h.Command((await _h.AcceptAsync(_h.Request())).Id);
        var approved = command with { Approval = new CommandApproval(_h.Supervisor, _h.Time.GetUtcNow(), _h.Time.GetUtcNow()) };

        var item = CommandLiveItem.Of(approved, _names);
        (item.IssuerUser, item.IssuerUserName, item.ApprovedByName).ShouldBe((_h.Operator.Value, "Olga Operator", "Sam Supervisor"));
        var dto = CommandsEndpoints.ToDto(approved, _names);
        (dto.IssuerUserName, dto.Approval!.ApprovedByName).ShouldBe(("Olga Operator", "Sam Supervisor"));
        CommandLiveItem.Of(command, _names).ApprovedByName.ShouldBeNull();

        var doors = new[] { _h.AddDoor(TestIds.Device(601)), _h.AddDoor(TestIds.Device(602)) };
        var group = _h.Groups.View((await _h.AcceptAsync(_h.Request() with { Target = new CommandTargetSpec.Devices(doors) })).Id)!;
        _h.Groups.Item(group.Id, null, _names)!.IssuerUserName.ShouldBe("Olga Operator");
        CommandsEndpoints.ToDto(group, _names).IssuerUserName.ShouldBe("Olga Operator");

        // Deleted: the id stays, there is no name.
        _names.Set(_h.Operator, null);
        item = CommandLiveItem.Of(approved, _names);
        (item.IssuerUser, item.IssuerUserName).ShouldBe((_h.Operator.Value, null));
        _h.Groups.Item(group.Id, null, _names)!.IssuerUserName.ShouldBeNull("not kept with the counted item");
    }

    private static Task<ILiveSubscription> StartingAsync(ILiveTopic topic, UserId user, LiveClientModel client, string filter) => Task.Run(
        async () =>
        {
            var subscription = (await topic.CreateAsync(new User(user), JsonDocument.Parse(filter).RootElement, null, client, Ct)).Value;
            await subscription.StartAsync(Ct);
            return subscription;
        }, Ct);

    private sealed class User(UserId id) : ICurrentUser
    {
        public bool Allowed { get; set; } = true;

        public bool IsAuthenticated => true;

        public UserId UserId => id;

        public SessionId SessionId => default;

        public ClientKind ClientKind => ClientKind.Web;

        public bool IsAdministrator => false;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(Allowed);

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult<IVisibleScope>(EverythingScope.Instance);
    }
}
