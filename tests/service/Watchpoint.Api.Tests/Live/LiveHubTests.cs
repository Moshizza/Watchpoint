using Watchpoint.Testing.Async;
using System.Net;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Api.Internal.Live;
using Watchpoint.Api.Tests.Support;
using Watchpoint.Identity.Contracts;
using Xunit;

namespace Watchpoint.Api.Tests.Live;

public sealed class LiveHubTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<ApiHost> StartAsync() => ApiHost.StartAsync(_ => { }, services: s => s.AddLiveTopic<EchoTopic>());

    private static HubConnection Connect(ApiHost host, string token, string query = "?v=1")
    {
        var builder = new HubConnectionBuilder()
            .WithUrl(new Uri(host.Server.BaseAddress, "/hub/v1" + query), o =>
            {
                o.Transports = HttpTransportType.WebSockets;
                o.HttpMessageHandlerFactory = _ => host.Server.CreateHandler();
                o.WebSocketFactory = (context, ct) => new ValueTask<System.Net.WebSockets.WebSocket>(host.Server.CreateWebSocketClient().ConnectAsync(new Uri(context.Uri + "&access_token=" + Uri.EscapeDataString(token)), ct));
                o.AccessTokenProvider = () => Task.FromResult<string?>(token);
            })
            .AddMessagePackProtocol();
        return builder.Build();
    }

    [Fact]
    public async Task API_U_031_Hub_refuses_an_unsupported_protocol_version_and_anonymous_callers()
    {
        await using var host = await StartAsync();
        var token = host.Tokens.Issue(admin: false, ClientKind.Desktop);

        var wrong = await host.Client.PostAsync($"/hub/v1/negotiate?v=2&access_token={token}", null, Ct);
        var missing = await host.Client.PostAsync($"/hub/v1/negotiate?access_token={token}", null, Ct);
        var anonymous = await host.Client.PostAsync("/hub/v1/negotiate?v=1", null, Ct);
        var ok = await host.Client.PostAsync($"/hub/v1/negotiate?v=1&access_token={token}", null, Ct);

        wrong.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await wrong.Content.ReadAsStringAsync(Ct)).ShouldContain("api.live.protocol_unsupported");
        missing.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        anonymous.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        ok.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task API_U_032_Connection_is_bound_to_the_session_and_the_fifth_is_refused()
    {
        await using var host = await StartAsync();
        var token = host.Tokens.Issue(admin: false, ClientKind.Desktop);
        var open = new List<HubConnection>();
        try
        {
            for (var i = 0; i < 4; i++)
            {
                var connection = Connect(host, token);
                await connection.StartAsync(Ct);
                open.Add(connection);
            }

            // The gate counts registered connections, and the server registers one in OnConnectedAsync, which can complete
            // just after the client's StartAsync returns: wait until all four are registered, or the fifth may slip through.
            var connections = host.Services.GetRequiredService<LiveConnections>();
            await Eventually.UntilAsync(() => connections.Count == 4, because: "four live connections", ct: Ct);

            var fifth = Connect(host, token);
            var ex = await Should.ThrowAsync<HttpRequestException>(() => fifth.StartAsync(Ct));
            ex.StatusCode.ShouldBe(HttpStatusCode.Conflict);

            var otherSession = Connect(host, host.Tokens.Issue(admin: false, ClientKind.Web));
            await otherSession.StartAsync(Ct);
            open.Add(otherSession);
            // The server registers a connection in OnConnectedAsync, which can complete just after the client's StartAsync returns.
            await Eventually.UntilAsync(() => connections.Count == 5, because: "five live connections", ct: Ct);
        }
        finally
        {
            foreach (var connection in open)
            {
                await connection.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task API_U_033_RenewToken_accepts_a_token_of_the_same_session_only()
    {
        await using var host = await StartAsync();
        var token = host.Tokens.Issue(admin: false, ClientKind.Desktop);
        var other = host.Tokens.Issue(admin: false, ClientKind.Desktop);
        await using var connection = Connect(host, token);
        await connection.StartAsync(Ct);

        var wrongSession = await Should.ThrowAsync<HubException>(() => connection.InvokeAsync("RenewToken", other, Ct));
        var garbage = await Should.ThrowAsync<HubException>(() => connection.InvokeAsync("RenewToken", "nope", Ct));

        wrongSession.Message.ShouldContain("identity.token.invalid");
        garbage.Message.ShouldContain("identity.token.invalid");
        await connection.InvokeAsync("RenewToken", token, Ct);
        (await connection.InvokeAsync<long>("Ping", 1L, Ct)).ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task API_U_054_Subscribe_over_SignalR_delivers_snapshot_and_deltas_as_MessagePack()
    {
        await using var host = await StartAsync();
        await using var connection = Connect(host, host.Tokens.Issue(admin: false, ClientKind.Desktop));
        var snapshots = new List<SnapshotMessage>();
        var deltas = new List<DeltaMessage>();
        var closing = new TaskCompletionSource<ClosingMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<SnapshotMessage>("Snapshot", m => { lock (snapshots) { snapshots.Add(m); } });
        connection.On<DeltaMessage>("Delta", m => { lock (deltas) { deltas.Add(m); } });
        connection.On<ClosingMessage>("Closing", m => closing.TrySetResult(m));
        await connection.StartAsync(Ct);

        var result = await connection.InvokeAsync<SubscribeResult>("Subscribe", new SubscriptionRequest("echo", """{"n":2}""", null, "mine"), Ct);
        var unknown = await connection.InvokeAsync<SubscribeResult>("Subscribe", new SubscriptionRequest("nope", null, null, null), Ct);

        result.Error.ShouldBeNull();
        result.SubscriptionId.ShouldBe("mine");
        unknown.Error.ShouldNotBeNull().Code.ShouldBe("api.live.topic_unknown");
        await Watchpoint.Testing.Async.Eventually.UntilAsync(() => { lock (snapshots) { return snapshots.Count == 1; } }, because: "snapshot", ct: Ct);
        LiveSerializer.Deserialize<TestDelta>(snapshots[0].ItemsMsgPack).Length.ShouldBe(2);
        host.Services.GetRequiredService<LiveConnections>().CloseAll("shutdown");
        (await closing.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct)).Reason.ShouldBe("shutdown");
    }

    [Fact]
    public async Task API_U_095_The_hub_does_no_work_for_a_connection_that_is_closing()
    {
        await using var host = await StartAsync();
        await using var connection = Connect(host, host.Tokens.Issue(admin: false, ClientKind.Desktop));
        await connection.StartAsync(Ct);
        var connections = host.Services.GetRequiredService<LiveConnections>();
        await Eventually.UntilAsync(() => connections.Count == 1, because: "connected", ct: Ct);
        var live = connections.Get(connection.ConnectionId!).ShouldNotBeNull();

        live.Close("sessionRevoked");

        (await Should.ThrowAsync<HubException>(() => connection.InvokeAsync<SubscribeResult>("Subscribe", new SubscriptionRequest("echo", """{"n":2}""", null, "late"), Ct))).Message.ShouldContain("api.live.connection_closed");
        live.SubscriptionCount.ShouldBe(0);

        // In steps: the timer of the cut starts in the background, maybe after the first one. All together less than the life of the token.
        await Real.AdvanceUntilAsync(host.Time, LiveConnection.ClosingGrace, () => connections.Count == 0, maxSteps: 2_000);
        connections.Count.ShouldBe(0, "cut");
    }

    [Fact]
    public async Task API_U_107_A_refused_call_writes_no_error_to_the_log()
    {
        await using var host = await StartAsync();
        await using var connection = Connect(host, host.Tokens.Issue(admin: false, ClientKind.Desktop));
        await connection.StartAsync(Ct);
        var connections = host.Services.GetRequiredService<LiveConnections>();
        await Eventually.UntilAsync(() => connections.Count == 1, because: "connected", ct: Ct);

        var garbage = await Should.ThrowAsync<HubException>(() => connection.InvokeAsync("RenewToken", "nope", Ct));
        connections.Get(connection.ConnectionId!).ShouldNotBeNull().Close("sessionRevoked");
        var closing = await Should.ThrowAsync<HubException>(() => connection.InvokeAsync<SubscribeResult>("Subscribe", new SubscriptionRequest("echo", """{"n":2}""", null, "late"), Ct));

        garbage.Message.ShouldEndWith("HubException: identity.token.invalid");
        closing.Message.ShouldEndWith("HubException: api.live.connection_closed");
        host.Logs.Entries.Where(e => e.Level >= LogLevel.Warning).ShouldBeEmpty();
        var refused = host.Logs.Entries.Where(e => e.EventId == 2037).ToList();
        refused.Select(e => e.Level).ShouldBe([LogLevel.Debug, LogLevel.Debug]);
        refused[0].RenderedMessage.ShouldContain("RenewToken");
        refused[0].RenderedMessage.ShouldContain("identity.token.invalid");
        refused[1].RenderedMessage.ShouldContain("Subscribe");
        refused[1].RenderedMessage.ShouldContain("api.live.connection_closed");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task API_U_108_An_unexpected_exception_in_a_hub_method_is_still_an_error(bool hubException)
    {
        Exception fault = hubException ? new HubException("Something is wrong.") : new InvalidOperationException("Something is wrong.");
        await using var host = await ApiHost.StartAsync(_ => { }, services: s => s.AddSingleton<ILiveTopic>(new FaultyTopic(fault)));
        await using var connection = Connect(host, host.Tokens.Issue(admin: false, ClientKind.Desktop));
        await connection.StartAsync(Ct);

        await Should.ThrowAsync<HubException>(() => connection.InvokeAsync<SubscribeResult>("Subscribe", new SubscriptionRequest("faulty", "{}", null, null), Ct));

        var error = host.Logs.Entries.Where(e => e.Level == LogLevel.Error).ShouldHaveSingleItem();
        error.Exception.ShouldBeSameAs(fault);
        host.Logs.Entries.ShouldNotContain(e => e.EventId == 2037);
    }

    private sealed class FaultyTopic(Exception fault) : ILiveTopic
    {
        public string Name => "faulty";

        public Watchpoint.Kernel.Ids.PermissionCode? Permission => null;

        public bool Coalescable => true;

        public int? MaxPerConnection => null;

        public IReadOnlyList<Type> ItemTypes => [typeof(TestDelta)];

        public ValueTask<Watchpoint.Kernel.Results.Result<ILiveSubscription>> CreateAsync(Watchpoint.Api.Contracts.ICurrentUser user, System.Text.Json.JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct) =>
            throw fault;
    }

    private sealed class EchoTopic : ILiveTopic
    {
        public string Name => "echo";

        public Watchpoint.Kernel.Ids.PermissionCode? Permission => null;

        public bool Coalescable => true;

        public int? MaxPerConnection => null;

        public IReadOnlyList<Type> ItemTypes => [typeof(TestDelta)];

        public ValueTask<Watchpoint.Kernel.Results.Result<ILiveSubscription>> CreateAsync(Watchpoint.Api.Contracts.ICurrentUser user, System.Text.Json.JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct) =>
            ValueTask.FromResult(Watchpoint.Kernel.Results.Result.Success<ILiveSubscription>(new ScriptSubscription(new CountingSink(sink, filter.GetProperty("n").GetInt32()), filter, resumeFrom)));
    }

    private sealed class CountingSink(ILiveSink inner, int count) : ILiveSink
    {
        public string SubscriptionId => inner.SubscriptionId;

        public void Snapshot(long sequence, IReadOnlyList<object> items, bool last) =>
            inner.Snapshot(sequence, [.. Enumerable.Range(0, count).Select(i => (object)new TestDelta("i" + i, []))], last);

        public void Delta(long sequence, object item, string? coalesceKey) => inner.Delta(sequence, item, coalesceKey);

        public void Resync(string reason) => inner.Resync(reason);
    }
}
