using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal.Live;
using Watchpoint.Kernel.Ids;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Testing;
using Watchpoint.Testing.Identity;
using Watchpoint.Testing.Live;
using Xunit;

namespace Watchpoint.Commands.Tests;

/// <summary>A group shows a user only the devices they may see (spec CMD §11, T2.03d).</summary>
[Trait("spec", "CMD")]
public sealed class GroupVisibilityTests : IDisposable
{
    private readonly CommandsHarness _h = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task CMD_U_078_A_group_counts_only_the_visible_devices()
    {
        var (group, doors) = await GroupAsync();
        Move(group, doors[0], CommandState.Verified);
        Move(group, doors[1], CommandState.Failed);

        var ofOne = Body(await GetAsync(Viewer(doors[0]), group));
        ofOne.Counters.ShouldBe(new CommandGroupCounters(1, 1, 0, 0, 1, 0, 0, 0));
        ofOne.Children.Select(c => c.DeviceId).ShouldBe([doors[0].Value]);
        ofOne.CompletedAt.ShouldNotBeNull();

        var ofPending = Body(await GetAsync(Viewer(doors[2]), group));
        ofPending.Counters.ShouldBe(new CommandGroupCounters(1, 0, 0, 0, 0, 0, 0, 1));
        ofPending.CompletedAt.ShouldBeNull();

        ((IStatusCodeHttpResult)await GetAsync(Viewer(_h.Door), group)).StatusCode.ShouldBe(StatusCodes.Status404NotFound);

        var ofIssuer = Body(await GetAsync(new User(_h.Operator) { Devices = new HashSet<DeviceId>() }, group));
        ofIssuer.Counters.Total.ShouldBe(3);
        ofIssuer.Children.Count.ShouldBe(3);
    }

    [Fact]
    public async Task CMD_U_079_The_live_group_counts_only_the_visible_devices()
    {
        var (group, doors) = await GroupAsync();
        var one = new LiveClientModel(Key);
        var none = new LiveClientModel(Key);
        await using var ofOne = await SubscribeAsync(Viewer(doors[0]), one, group);
        await using var ofNone = await SubscribeAsync(Viewer(_h.Door), none, group);
        one.Shown<CommandGroupLiveItem>(group.Value.ToString())!.Total.ShouldBe(1);

        // A hidden device: nothing to tell.
        Move(group, doors[1], CommandState.Failed);
        await ofOne.SettledAsync();
        one.DeltaSizes.ShouldBeEmpty();

        _h.Time.Advance(TimeSpan.FromSeconds(1));
        Move(group, doors[0], CommandState.Verified);
        await ofOne.SettledAsync();
        await ofNone.SettledAsync();
        var shown = one.Shown<CommandGroupLiveItem>(group.Value.ToString())!;
        (shown.Total, shown.Succeeded, shown.Failed, shown.Pending).ShouldBe((1, 1, 0, 0));
        shown.CompletedAt.ShouldNotBeNull();
        none.View.ShouldBeEmpty();
    }

    [Fact]
    public async Task CMD_U_080_A_change_of_rights_updates_an_open_group_list()
    {
        var (group, doors) = await GroupAsync();
        Move(group, doors[1], CommandState.Failed);
        var viewer = Viewer(doors[0]);
        var client = new LiveClientModel(Key);
        await using var subscription = await SubscribeAsync(viewer, client, group);

        viewer.Devices = new HashSet<DeviceId> { doors[0], doors[1] };
        await subscription.ResyncAsync("rightsChanged", Ct);
        var shown = client.Shown<CommandGroupLiveItem>(group.Value.ToString())!;
        (shown.Total, shown.Failed, shown.Pending).ShouldBe((2, 1, 1));

        viewer.Devices = new HashSet<DeviceId>();
        await subscription.ResyncAsync("rightsChanged", Ct);
        client.View.ShouldBeEmpty();
    }

    private static string Key(object item) => ((CommandGroupLiveItem)item).Id.ToString();

    private User Viewer(DeviceId device) => new(_h.Supervisor) { Devices = new HashSet<DeviceId> { device } };

    private async Task<(CommandId Group, DeviceId[] Doors)> GroupAsync()
    {
        var doors = new[] { _h.AddDoor(TestIds.Device(601)), _h.AddDoor(TestIds.Device(602)), _h.AddDoor(TestIds.Device(603)) };
        var group = (await _h.AcceptAsync(_h.Request() with { Target = new CommandTargetSpec.Devices(doors) })).Id;
        _h.Time.Advance(TimeSpan.FromSeconds(1));
        return (group, doors);
    }

    private void Move(CommandId group, DeviceId door, CommandState state) =>
        _h.Groups.Changed(_h.Directory.All(_h.Time.GetUtcNow()).Single(c => c.GroupId == group && c.Target == door) with { State = state });

    private async Task<IResult> GetAsync(User user, CommandId group)
    {
        var context = new DefaultHttpContext();
        context.Features.Set<ICurrentUser>(user);
        return await CommandsEndpoints.GetGroupAsync(group.Value, context, _h.Groups, new FakeUserNames(), Ct);
    }

    private static CommandsEndpoints.GroupDto Body(IResult result) =>
        ((IValueHttpResult)result).Value.ShouldBeOfType<CommandsEndpoints.GroupDto>();

    private async Task<ILiveSubscription> SubscribeAsync(User user, LiveClientModel client, CommandId group)
    {
        var filter = JsonDocument.Parse($$"""{"ids":["{{group.Value}}"]}""").RootElement;
        var subscription = (await new CommandGroupsTopic(_h.Groups, new FakeUserNames()).CreateAsync(user, filter, null, client, Ct)).Value;
        await subscription.StartAsync(Ct);
        return subscription;
    }

    private sealed class User(UserId id) : ICurrentUser, IVisibleScope
    {
        public IReadOnlySet<DeviceId>? Devices { get; set; }

        public bool IsEverything => Devices is null;

        public bool IsAuthenticated => true;

        public UserId UserId => id;

        public SessionId SessionId => default;

        public ClientKind ClientKind => ClientKind.Web;

        public bool IsAdministrator => false;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(true);

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult<IVisibleScope>(this);
    }
}
