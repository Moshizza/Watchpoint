using System.Text.Json;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal.Live;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Live;
using Xunit;

namespace Watchpoint.Commands.Tests;

/// <summary>The <c>commands</c>, <c>approvals</c> and <c>commandGroups</c> topics lose no update (spec API §8.4; T1.25e).</summary>
[Trait("layer", "U")]
[Trait("spec", "API")]
public sealed class LiveOrderTests : IDisposable
{
    private readonly CommandsHarness _h = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task API_U_065_A_command_changing_during_the_snapshot_is_shown_as_it_is_now()
    {
        var command = _h.Command((await _h.AcceptAsync(_h.Request())).Id);
        var client = new LiveClientModel(i => ((CommandLiveItem)i).Id.ToString());

        using var held = client.HoldNextSnapshot();
        var starting = StartingAsync(new CommandsTopic(_h.Directory, _h.Time), _h.Operator, client, """{"mine":true}""");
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
        var starting = StartingAsync(new ApprovalsTopic(_h.Directory, _h.Authorizer, _h.Time), _h.Supervisor, client, "{}");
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
        var starting = StartingAsync(new CommandGroupsTopic(_h.Groups), _h.Operator, client, $$"""{"ids":["{{group.Value}}"]}""");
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
        await using var subscription = (await new CommandsTopic(_h.Directory, _h.Time).CreateAsync(viewer, JsonDocument.Parse("""{"all":true}""").RootElement, null, client, Ct)).Value;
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
