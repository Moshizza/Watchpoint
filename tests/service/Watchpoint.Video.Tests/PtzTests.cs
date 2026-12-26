using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Shouldly;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Results;
using Watchpoint.Rights.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Ids;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Ptz;
using Xunit;

namespace Watchpoint.Video.Tests;

/// <summary>Moving a camera from a client (spec VID §7).</summary>
[Trait("layer", "U")]
[Trait("spec", "VID")]
public sealed class PtzTests
{
    private const string Left = """{"action":"move","pan":-0.5}""";
    private const string Stop = """{"action":"stop"}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task VID_U_084_The_right_is_asked_at_every_operation_and_its_priority_goes_to_the_lock()
    {
        await using var node = await VideoHarness.StartAsync();
        node.Grants.Limits = new GrantConstraints(PtzPriority: 7);

        (await node.Service.MoveAsync(VideoHarness.Camera, new PtzRequest(PtzAction.Home), VideoHarness.Alice, Ct)).IsSuccess.ShouldBeTrue();
        var caller = node.Lock.Moves.Single().Caller;
        (caller.Name, caller.Priority, caller.Id).ShouldBe(("Alice Martin", 7, VideoHarness.Alice.User.Value));
        (caller.Actor.IpAddress, caller.Actor.Workstation).ShouldBe((VideoHarness.Alice.Address, VideoHarness.Alice.Workstation));

        node.Lock.Refusal = Error.Conflict(PtzErrors.Locked, ("by", "Bob"));
        (await node.Service.MoveAsync(VideoHarness.Camera, new PtzRequest(PtzAction.Home), VideoHarness.Alice, Ct)).Error.Args["by"].ShouldBe("Bob");
        node.Lock.Refusal = null;

        node.Grants.Denied["video.ptz"] = "common.forbidden";
        (await node.Service.MoveAsync(VideoHarness.Camera, new PtzRequest(PtzAction.Home), VideoHarness.Alice, Ct)).Error.Code.Value.ShouldBe("common.forbidden");
        (await node.Service.MoveAsync(VideoHarness.Camera, new PtzRequest(PtzAction.Release), VideoHarness.Alice, Ct)).Error.Code.Value.ShouldBe("common.forbidden");
        (await node.Service.GetPresetsAsync(VideoHarness.Camera, VideoHarness.Alice, Ct)).Error.Code.Value.ShouldBe("common.forbidden");
        (await node.Service.RequestPtzAsync(VideoHarness.Camera, VideoHarness.Alice, Ct)).Error.Code.Value.ShouldBe("common.forbidden");
        node.Grants.Denied["operate.devices.view"] = "common.forbidden";
        (await node.Service.MoveAsync(VideoHarness.Camera, new PtzRequest(PtzAction.Home), VideoHarness.Alice, Ct)).Error.Code.Value.ShouldBe("registry.device.not_found");
        node.Lock.Moves.Count.ShouldBe(2);
        node.Lock.LetGo.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{"action":"move","pan":-1,"tilt":1}""", null)]
    [InlineData("""{"action":"move","pan":1.01}""", "/pan")]
    [InlineData("""{"action":"preset","preset":"1"}""", null)]
    [InlineData("""{"action":"preset"}""", "/preset")]
    [InlineData("""{"action":"centre","x":0.5,"y":0.5,"factor":2}""", null)]
    [InlineData("""{"action":"centre","x":0.5}""", "/y")]
    [InlineData("""{"action":"centre","x":0.5,"y":0.5,"factor":0}""", "/factor")]
    [InlineData("""{"action":"area","x":0,"y":0,"width":1,"height":2}""", "/height")]
    [InlineData("""{"action":"focus"}""", "/speed")]
    [InlineData("""{"action":"iris","speed":-1}""", null)]
    public void VID_U_085_An_operation_has_the_values_it_needs_and_no_wrong_ones(string json, string? wrong)
    {
        var read = JsonSerializer.Deserialize<PtzRequest>(json, Watchpoint.Api.Contracts.ApiJson.Options)!.ToOperation();

        if (wrong is null)
        {
            read.IsSuccess.ShouldBeTrue();
            if (read.Value is PtzOperation.ContinuousMove move)
            {
                move.Limit.ShouldBe(TimeSpan.FromSeconds(1));
            }
        }
        else
        {
            read.Error.FieldErrors.Single().Path.ShouldBe(wrong);
        }
    }

    [Fact]
    public async Task VID_U_086_A_client_knows_who_has_the_camera_also_while_it_does_nothing()
    {
        await using var node = await VideoHarness.StartAsync();
        var client = await OpenAsync(node);
        (await client.ReadAsync()).ShouldBe("""{"type":"state","by":null,"until":null,"mine":false}""");

        await client.SendAsync(Left);
        (await client.ReadAsync()).ShouldBe("""{"type":"state","by":"Alice Martin","until":"2026-01-15T10:00:30+00:00","mine":true}""".Replace("2026-01-15T10:00:30+00:00", JsonSerializer.Serialize(ScriptedVideoProvider.T0.AddSeconds(30), Watchpoint.Api.Contracts.ApiJson.Options).Trim('"'), StringComparison.Ordinal));

        // Somebody takes it: this client says nothing and is told.
        node.Lock.State = new PtzState(TestIds.Uuid(99), "Chief", null);
        node.Time.Advance(TimeSpan.FromSeconds(1));
        (await client.ReadAsync()).ShouldBe("""{"type":"state","by":"Chief","until":null,"mine":false}""");

        // And what it tries is refused, each time.
        node.Lock.Refusal = Error.Conflict(PtzErrors.Locked, ("by", "Chief"));
        await client.SendAsync(Stop);
        (await client.ReadAsync()).ShouldBe("""{"type":"error","error":"video.ptz.locked"}""");

        await client.SendAsync("""{"action":"release"}""");
        (await client.ReadAsync()).ShouldBe("""{"type":"state","by":null,"until":null,"mine":false}""");
        await client.CloseAsync();
        await client.Served;
    }

    [Theory]
    [InlineData("left")]
    [InlineData("sessionRevoked")]
    [InlineData("rightLost")]
    [InlineData("cameraGone")]
    [InlineData("sessionEnded")]
    [InlineData("shutdown")]
    [InlineData("protocol")]
    public async Task VID_U_087_What_a_client_moves_stops_with_its_connection_whatever_ended_it(string reason)
    {
        await using var node = await VideoHarness.StartAsync();
        using var gone = new CancellationTokenSource();
        var client = await OpenAsync(node, gone);
        await client.SendAsync(Left);
        await Eventually.UntilAsync(() => node.Lock.Moves.Count == 1, ct: Ct);
        node.Lock.Ended.ShouldBeEmpty();
        var said = client.ReasonAsync();

        switch (reason)
        {
            case "left":
                await client.CloseAsync();
                break;
            case "sessionRevoked":
                node.Sessions.Revoked[VideoHarness.Alice.Session] = true;
                break;
            case "rightLost":
                node.Grants.Denied["video.ptz"] = "common.forbidden";
                break;
            case "cameraGone":
                node.Cameras.InUse = false;
                break;
            case "sessionEnded":
                node.Time.Advance(TimeSpan.FromHours(12));
                break;
            case "shutdown":
                await gone.CancelAsync();
                break;
            default:
                await client.SendAsync("""{"action":"move","pan":7}""");
                break;
        }

        await node.AdvanceAsync(TimeSpan.FromSeconds(1), () => client.Served.IsCompleted);
        await client.Served;
        node.Lock.Ended.ShouldBe([node.Lock.Moves[0].Caller.Source]);
        node.Lock.LetGo.Count.ShouldBe(reason == "rightLost" ? 1 : 0);
        node.Ptz.CountOf(VideoHarness.Alice.User).ShouldBe(0);
        if (reason is not ("left" or "shutdown"))
        {
            (await said).ShouldBe(reason);
        }
    }

    [Fact]
    public async Task VID_U_087_A_client_that_is_being_told_something_is_told_the_end_too()
    {
        await using var node = await VideoHarness.StartAsync();
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = await OpenAsync(node, wrap: s => new SlowSocket(s, taken.Task));
        var said = client.ReasonAsync();

        node.Sessions.Revoked[VideoHarness.Alice.Session] = true;
        await node.AdvanceAsync(TimeSpan.FromSeconds(1), () => !node.Lock.Ended.IsEmpty);
        taken.SetResult();

        await client.Served;
        (await said).ShouldBe("sessionRevoked");
    }

    [Fact]
    public async Task VID_U_088_Not_more_than_ten_moves_a_second_reach_the_camera_and_the_newest_counts()
    {
        await using var node = await VideoHarness.StartAsync();
        var client = await OpenAsync(node);
        await client.SendAsync(Left);
        await Eventually.UntilAsync(() => node.Lock.Moves.Count == 1, ct: Ct);

        for (var i = 1; i <= 50; i++)
        {
            await client.SendAsync($$"""{"action":"move","pan":{{(i / 100.0).ToString(System.Globalization.CultureInfo.InvariantCulture)}}}""");
        }

        // A preset is not a move: it shows that all of them arrived, and waits for its turn.
        await client.SendAsync("""{"action":"home"}""");
        await Task.Delay(TimeSpan.FromMilliseconds(200), TimeProvider.System, Ct);
        node.Lock.Moves.Count.ShouldBe(1);
        node.Time.Advance(PtzSession.Pace);
        await Eventually.UntilAsync(() => node.Lock.Moves.Count == 3, ct: Ct);
        node.Lock.Moves[1].Operation.ShouldBeOfType<PtzOperation.ContinuousMove>().Pan.ShouldBe(0.5);
        node.Lock.Moves[2].Operation.ShouldBeOfType<PtzOperation.Home>();
        node.Lock.Moves.Select(m => m.Caller.Number).ShouldBe([1, 2, 3]);

        // A stop does not wait behind a move that waits.
        await client.SendAsync(Left);
        await client.SendAsync(Stop);
        node.Time.Advance(PtzSession.Pace);
        await Eventually.UntilAsync(() => node.Lock.Moves[^1].Operation is PtzOperation.Stop, ct: Ct);
        await client.CloseAsync();
        await client.Served;
    }

    [Fact]
    public async Task VID_U_089_A_ticket_to_move_is_not_one_to_watch_and_is_good_once()
    {
        await using var node = await VideoHarness.StartAsync();
        async Task<string> TicketAsync() => (await node.Service.RequestPtzAsync(VideoHarness.Camera, VideoHarness.Alice, Ct)).Value.Ticket;

        node.Viewers.Admit(await TicketAsync(), VideoHarness.Alice.Address).Error.Code.Value.ShouldBe(VideoErrors.TicketInvalid);
        node.Ptz.Admit((await node.TicketAsync()).Ticket, VideoHarness.Alice.Address).Error.Code.Value.ShouldBe(VideoErrors.TicketInvalid);
        node.Ptz.Admit(await TicketAsync(), "10.0.0.9").Error.Code.Value.ShouldBe(VideoErrors.TicketInvalid);
        var ticket = await TicketAsync();
        node.Ptz.Admit(ticket, VideoHarness.Alice.Address).IsSuccess.ShouldBeTrue();
        node.Ptz.Admit(ticket, VideoHarness.Alice.Address).Error.Code.Value.ShouldBe(VideoErrors.TicketInvalid);

        ticket = await TicketAsync();
        node.Grants.Denied["video.ptz"] = "common.forbidden";
        node.Ptz.Admit(ticket, VideoHarness.Alice.Address).Error.Code.Value.ShouldBe("common.forbidden");
        (await node.Service.RequestPtzAsync(VideoHarness.Camera, VideoHarness.Alice, Ct)).ToString().ShouldNotContain("ticket=");
    }

    [Fact]
    public async Task VID_U_090_A_person_has_a_limit_of_connections_to_move_cameras()
    {
        await using var node = await VideoHarness.StartAsync(new VideoSettings { MaxStreamsPerUser = 2 });
        var open = await OpenAsync(node);
        (await node.Service.RequestPtzAsync(VideoHarness.Camera, VideoHarness.Alice, Ct)).IsSuccess.ShouldBeTrue();

        (await node.Service.RequestPtzAsync(VideoHarness.Camera, VideoHarness.Alice, Ct)).Error.Code.Value.ShouldBe(VideoErrors.LimitReached);
        (await node.Service.RequestLiveAsync(VideoHarness.Camera, StreamProfile.Main, VideoHarness.Alice, Ct)).IsSuccess.ShouldBeTrue("they are counted apart");
        await open.CloseAsync();
        await open.Served;
    }

    private static async Task<Client> OpenAsync(VideoHarness node, CancellationTokenSource? gone = null, Func<WebSocket, WebSocket>? wrap = null)
    {
        var ticket = (await node.Service.RequestPtzAsync(VideoHarness.Camera, VideoHarness.Alice, Ct)).Value;
        ticket.WsUrl.ShouldBe("/video/v1/ptz?ticket=" + ticket.Ticket);
        var grant = node.Ptz.Admit(ticket.Ticket, VideoHarness.Alice.Address).Value;
        var (near, far) = await SocketPair.CreateAsync();
        return new Client(near, node.Ptz.ServeAsync(grant, wrap?.Invoke(far) ?? far, gone?.Token ?? CancellationToken.None));
    }

    private sealed class Client(WebSocket socket, Task served)
    {
        public Task Served => served;

        public Task SendAsync(string json) => socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, Ct);

        public async Task<string?> ReadAsync() => await SocketPair.ReadAsync(socket) is { } text ? Encoding.UTF8.GetString(text) : null;

        public Task CloseAsync() => socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, Ct);

        public async Task<string?> ReasonAsync()
        {
            while (await ReadAsync() is not null)
            {
            }

            return socket.CloseStatusDescription;
        }
    }
}
