using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Shouldly;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal;
using Watchpoint.Commands.Internal.Groups;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Commands.Tests;

/// <summary>The commands of a group that nobody asked for, because the node that took the request was gone (spec CMD §10; #450 point 3).</summary>
[Trait("layer", "U")]
[Trait("spec", "CMD")]
public sealed class MissingChildrenTests : IAsyncDisposable
{
    private static readonly DeviceId _lost = TestIds.Device(2);
    private readonly FakeSys _sys = new();
    private readonly List<CommandsHarness> _nodes = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var node in _nodes)
        {
            await node.DisposeAsync();
        }
    }

    [Fact]
    public async Task CMD_U_139_Another_node_ends_a_child_nobody_asked_for_once_its_time_is_over_and_a_late_request_changes_nothing()
    {
        var a = Node();
        var group = await RequestAsync(a);
        var b = Node(dispatch: true);
        b.Channel.Handler = _ => ConnectorCommandResult.Succeeded();
        b.Follow(a.Log);
        b.ReadGroups();
        var missing = new MissingChildren(b.Groups, b.Service, b.Time, b.LoggerOf<MissingChildren>());

        // While it could still be sent, it is left to the node that took the request, and shown as asked for, without a command.
        Child(b, group).ShouldBe(new CommandGroupChild(_lost, null, CommandState.Requested));
        b.Service.GetGroup(group).Value.CompletedAt.ShouldBeNull();
        b.Time.Advance(b.Options.DefaultExpiry + b.Options.MissingAfter - TimeSpan.FromSeconds(1));
        await missing.CheckAsync();
        Asked(b).ShouldBe(0);
        b.Time.Advance(TimeSpan.FromSeconds(1));
        b.Groups.Write(false);
        await missing.CheckAsync();
        Asked(b).ShouldBe(0, "only the node that writes the groups");

        b.Groups.Write(true);
        await missing.CheckAsync();
        await Eventually.UntilAsync(() => Child(b, group).State == CommandState.Expired, ct: TestContext.Current.CancellationToken);
        var command = b.Command(Child(b, group).CommandId!.Value);
        (command.GroupId, command.Target, command.Reason, command.DispatchedAt).ShouldBe((group, _lost, "drill", null));
        b.Channel.Calls.ShouldNotContain(c => c.CommandId == command.Id.Value);
        b.Logs.WithEventId(2447).ShouldHaveSingleItem();
        await missing.CheckAsync();
        Asked(b).ShouldBe(1, "it is not missing any more");

        // The first node is back and still wants it.
        var asked = a.Operations.Asked.Count;
        a.Operations.Owner = p => p == Partitioning.Of(_lost) ? b : null;
        a.Operations.Unowned = _ => false;
        await Eventually.UntilAsync(
            () =>
            {
                a.Time.Advance(TimeSpan.FromSeconds(1));
                return a.Operations.Asked.Count > asked;
            },
            ct: TestContext.Current.CancellationToken);
        await b.TickAsync(_lost);
        Asked(b).ShouldBe(1);

        // What was not sent can be asked for again.
        var retry = (await b.Service.RetryFailedAsync(group, b.User(), null, null, TestContext.Current.CancellationToken)).ShouldBeSuccess();
        b.Service.GetGroup(retry.Id).ShouldBeSuccess().Children.ShouldContain(c => c.Target == _lost);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CMD_U_140_A_missing_child_is_never_sent_whatever_the_options_of_this_node_or_the_age_of_the_record(bool older)
    {
        var a = Node();
        var group = await RequestAsync(a);
        if (older)
        {
            // Written before the records said when their time is over.
            var record = _sys.Records.Single(r => r.Kind == CommandGroupRecordKinds.Requested);
            var body = JsonSerializer.Deserialize<CommandGroupRequestedBody>(record.Body, CommandRecordCodec.Json)!;
            body.ExpiresAt.ShouldBe(record.Ts + a.Options.DefaultExpiry);
            _sys.Replace(record.Id, record with { Body = CommandsHarness.Records.SerializeBody(record.Kind, body with { ExpiresAt = null }) });
        }

        var b = Node(dispatch: true, o => o.DefaultExpiry = TimeSpan.FromDays(3));
        b.Channel.Handler = _ => ConnectorCommandResult.Succeeded();
        b.Follow(a.Log);
        b.ReadGroups();
        var missing = new MissingChildren(b.Groups, b.Service, b.Time, b.LoggerOf<MissingChildren>());
        if (older)
        {
            b.Time.Advance(TimeSpan.FromDays(3));
            await missing.CheckAsync();
            Child(b, group).CommandId.ShouldBeNull("it may have been meant for the next day");
            b.Time.Advance(CommandsOptions.MaxNotBeforeAhead + b.Options.ApprovalWindow);
        }
        else
        {
            b.Time.Advance(a.Options.DefaultExpiry);
        }

        b.Time.Advance(b.Options.MissingAfter);
        await missing.CheckAsync();

        await Eventually.UntilAsync(() => Child(b, group).State == CommandState.Expired, ct: TestContext.Current.CancellationToken);
        b.Channel.Calls.ShouldNotContain(c => c.CommandId == Child(b, group).CommandId!.Value.Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CMD_U_141_A_command_that_waits_for_an_approval_or_for_its_start_keeps_its_own_time(bool approval)
    {
        var a = Node();
        var own = approval ? a.Options.ApprovalWindow : TimeSpan.FromHours(3);
        if (approval)
        {
            a.Authorizer.Allowed[a.Operator] = new CommandConstraints(ApprovalRequired: true);
        }

        var group = await RequestAsync(a, approval ? null : a.Time.GetUtcNow() + own);
        var b = Node(dispatch: true);
        b.Authorizer.Allowed[a.Operator] = a.Authorizer.Allowed[a.Operator];
        b.Channel.Handler = _ => ConnectorCommandResult.Succeeded();
        b.Follow(a.Log);
        b.ReadGroups();
        var missing = new MissingChildren(b.Groups, b.Service, b.Time, b.LoggerOf<MissingChildren>());

        b.Time.Advance(own + b.Options.DefaultExpiry + b.Options.MissingAfter - TimeSpan.FromSeconds(1));
        await missing.CheckAsync();
        Asked(b).ShouldBe(0);
        b.Time.Advance(TimeSpan.FromSeconds(1));
        await missing.CheckAsync();
        Asked(b).ShouldBe(1);
        await b.TickAsync(_lost);
        await Eventually.UntilAsync(() => Child(b, group).State == (approval ? CommandState.Rejected : CommandState.Expired), ct: TestContext.Current.CancellationToken);
        b.Channel.Calls.ShouldNotContain(c => c.CommandId == Child(b, group).CommandId!.Value.Value);
    }

    [Fact]
    public async Task CMD_U_142_A_node_that_sends_and_whose_clock_is_behind_does_not_send_a_missing_child()
    {
        var a = Node();
        var group = await RequestAsync(a);
        var b = Node();
        var sender = Node(dispatch: true);
        sender.Channel.Handler = _ => ConnectorCommandResult.Succeeded();
        b.Operations.Owner = _ => sender;
        sender.Partitions.Appended += b.Follow;
        foreach (var node in new[] { b, sender })
        {
            node.Follow(a.Log);
            node.ReadGroups();
        }

        // As far behind as it may be: there, the time of the child is over this moment.
        b.Time.Advance(b.Options.DefaultExpiry + b.Options.MissingAfter);
        sender.Time.Advance(b.Options.DefaultExpiry);
        await new MissingChildren(b.Groups, b.Service, b.Time, b.LoggerOf<MissingChildren>()).CheckAsync();

        await Eventually.UntilAsync(() => Child(b, group).State == CommandState.Expired, ct: TestContext.Current.CancellationToken);
        Asked(sender).ShouldBe(1);

        // Where the cluster allows more, it waits longer.
        CommandsOptions.FromConfiguration(Settings("00:00:02")).MissingAfter.ShouldBe(b.Options.MissingAfter);
        CommandsOptions.FromConfiguration(Settings("00:00:25")).MissingAfter.ShouldBe(TimeSpan.FromSeconds(25));
        sender.Channel.Calls.ShouldNotContain(c => c.CommandId == Child(b, group).CommandId!.Value.Value);

        static IConfiguration Settings(string skew) => new ConfigurationBuilder().AddInMemoryCollection([new("Cluster:MaxClockSkew", skew)]).Build();
    }

    /// <summary>How often the lost door was asked for in the partitions of a node.</summary>
    private static int Asked(CommandsHarness node) => node.Log.Count(r => r.Envelope.Kind == CommandRecordKinds.Requested && r.Envelope.Dev == _lost);

    private static CommandGroupChild Child(CommandsHarness node, CommandId group) => node.Service.GetGroup(group).ShouldBeSuccess().Children.Single(c => c.Target == _lost);

    /// <summary>Requests a group on a node that finds no owner for the partition of the second door, and is gone then.</summary>
    private static async Task<CommandId> RequestAsync(CommandsHarness node, DateTimeOffset? notBefore = null)
    {
        List<DeviceId> doors = [.. Enumerable.Range(1, 4).Select(i => TestIds.Device(i))];
        doors.Count(d => Partitioning.Of(d) == Partitioning.Of(_lost)).ShouldBe(1);
        node.Operations.Unowned = p => p == Partitioning.Of(_lost);
        return (await node.AcceptAsync(node.Request(reason: "drill", notBefore: notBefore) with { Target = new CommandTargetSpec.Devices(doors) })).Id;
    }

    private CommandsHarness Node(bool dispatch = false, Action<CommandsOptions>? configure = null)
    {
        var node = new CommandsHarness(configure, dispatch: dispatch, sys: _sys);
        for (var i = 1; i <= 4; i++)
        {
            node.AddDoor(TestIds.Device(i));
        }

        _nodes.Add(node);
        return node;
    }
}
