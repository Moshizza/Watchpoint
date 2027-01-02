using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Internal.Idempotency;
using Watchpoint.Api.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Testing.Async;
using Xunit;
using static Watchpoint.Api.Tests.ProblemTests;

namespace Watchpoint.Api.Tests;

public sealed class VersioningAndIdempotencyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Thing
    {
        public long Version { get; set; } = 3;
    }

    private static void MapThing(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder app, Thing thing)
    {
        var g = app.MapGroup("/api/v1/things").RequirePermission("operate.things.view").Versioned();
        g.MapGet("/1", () => HttpResults.Versioned(new { name = "one" }, thing.Version)).WithName("Things_GetThing");
        g.MapPatch("/1", (HttpContext c) =>
        {
            if (c.ExpectedVersion() != thing.Version)
            {
                var invariant = System.Globalization.CultureInfo.InvariantCulture;
                return HttpResults.Problem(CommonErrors.VersionConflict(c.ExpectedVersion()!.Value.ToString(invariant), thing.Version.ToString(invariant)));
            }

            thing.Version++;
            return HttpResults.Versioned(new { name = "one" }, thing.Version);
        }).WithName("Things_PatchThing");
    }

    [Fact]
    public async Task API_U_011_Versioned_patch_without_If_Match_answers_428()
    {
        await using var host = await ApiHost.StartAsync(app => MapThing(app, new Thing()));
        using var client = host.ClientFor();

        using var content = new StringContent("{}", Encoding.UTF8, "application/merge-patch+json");
        await ProblemOf(await client.PatchAsync("/api/v1/things/1", content, Ct), (HttpStatusCode)428, "common.version.required");
    }

    [Fact]
    public async Task API_U_012_ETag_written_on_GET_and_stale_If_Match_answers_412()
    {
        await using var host = await ApiHost.StartAsync(app => MapThing(app, new Thing()));
        using var client = host.ClientFor();

        var get = await client.GetAsync("/api/v1/things/1", Ct);
        get.Headers.ETag!.Tag.ShouldBe("\"3\"");

        using var ok = new HttpRequestMessage(HttpMethod.Patch, "/api/v1/things/1") { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        ok.Headers.TryAddWithoutValidation("If-Match", "\"3\"");
        var patched = await client.SendAsync(ok, Ct);
        patched.StatusCode.ShouldBe(HttpStatusCode.OK);
        patched.Headers.ETag!.Tag.ShouldBe("\"4\"");

        using var stale = new HttpRequestMessage(HttpMethod.Patch, "/api/v1/things/1") { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        stale.Headers.TryAddWithoutValidation("If-Match", "\"3\"");
        await ProblemOf(await client.SendAsync(stale, Ct), HttpStatusCode.PreconditionFailed, "common.version.conflict");

        using var garbage = new HttpRequestMessage(HttpMethod.Patch, "/api/v1/things/1") { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        garbage.Headers.TryAddWithoutValidation("If-Match", "\"abc\"");
        await ProblemOf(await client.SendAsync(garbage, Ct), HttpStatusCode.BadRequest, "common.validation.failed");
    }

    private sealed class Counter
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public TaskCompletionSource? Gate { get; set; }

        public async Task<IResult> InvokeAsync()
        {
            var n = Interlocked.Increment(ref _calls);
            if (Gate is { } gate)
            {
                await gate.Task;
            }

            return Results.Created("/api/v1/orders/" + n, new { n });
        }
    }

    private static HttpRequestMessage Post(string key, string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/orders") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("Idempotency-Key", key);
        return request;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task API_U_117_A_write_that_met_another_one_is_a_conflict_that_can_be_sent_again_with_its_key(bool thrown)
    {
        var calls = 0;
        await using var host = await ApiHost.StartAsync(app => app.MapPost("/api/v1/orders", () => ++calls > 1
            ? Results.Created("/api/v1/orders/1", new { n = 1 })
            : thrown ? throw new InvalidOperationException("the save failed", new CollisionException()) : HttpResults.Problem(Error.Create(ErrorKind.Conflict, "registry.write.busy")))
            .RequireAuthentication().Idempotent().WithName("Orders_Create"));
        using var client = host.ClientFor();

        await ProblemOf(await client.SendAsync(Post("k", "{}"), Ct), HttpStatusCode.Conflict, thrown ? "storage.write.busy" : "registry.write.busy");
        calls.ShouldBe(1, "the server does not repeat it by itself");
        host.Logs.WithEventId(2001).ShouldBeEmpty();
        host.Logs.WithEventId(2038).Count().ShouldBe(thrown ? 1 : 0);

        (await client.SendAsync(Post("k", "{}"), Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await client.SendAsync(Post("k", "{}"), Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
        calls.ShouldBe(2, "what was done once is not done again");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("08006")]
    [InlineData("57P01")]
    public async Task API_U_118_A_write_whose_outcome_nobody_knows_is_not_called_a_conflict(string? state)
    {
        await using var host = await ApiHost.StartAsync(app => app.MapPost("/api/v1/orders", IResult () => throw new InvalidOperationException("the commit failed", new CollisionException(state)))
            .RequireAuthentication().Idempotent().WithName("Orders_Create"));
        using var client = host.ClientFor();

        await ProblemOf(await client.SendAsync(Post("k", "{}"), Ct), HttpStatusCode.InternalServerError, "common.internal");
        host.Logs.WithEventId(2038).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("08006")]
    [InlineData("57P01")]
    public async Task API_U_130_A_request_that_lost_the_database_on_its_way_is_not_run_again_with_its_key(string? state)
    {
        var calls = 0;
        await using var host = await ApiHost.StartAsync(app => app.MapPost("/api/v1/orders", IResult () =>
        {
            calls++;
            throw new InvalidOperationException("the commit failed", new CollisionException(state, passes: true));
        }).RequireAuthentication().Idempotent().WithName("Orders_Create"));
        using var client = host.ClientFor();

        for (var i = 0; i < 3; i++)
        {
            await ProblemOf(await client.SendAsync(Post("k", "{}"), Ct), HttpStatusCode.InternalServerError, "common.internal");
        }

        calls.ShouldBe(1, "it may be written");
        await ProblemOf(await client.SendAsync(Post("another", "{}"), Ct), HttpStatusCode.InternalServerError, "common.internal");
        calls.ShouldBe(2);
    }

    [Fact]
    public async Task API_U_130_A_request_that_failed_for_another_reason_runs_again_with_its_key()
    {
        var calls = 0;
        await using var host = await ApiHost.StartAsync(app => app.MapPost("/api/v1/orders", IResult () =>
            ++calls == 1 ? throw new InvalidOperationException("a bug", new CollisionException("23505")) : Results.Created("/api/v1/orders/1", new { n = 1 }))
            .RequireAuthentication().Idempotent().WithName("Orders_Create"));
        using var client = host.ClientFor();

        await ProblemOf(await client.SendAsync(Post("k", "{}"), Ct), HttpStatusCode.InternalServerError, "common.internal");
        (await client.SendAsync(Post("k", "{}"), Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    /// <summary>A write that is on its way when something happens, and then runs to its end or not.</summary>
    private sealed class Write
    {
        private int _begun;

        public int Begun => Volatile.Read(ref _begun);

        public int Written { get; private set; }

        public TaskCompletionSource Go { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IResult> RunAsync(HttpContext http, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _begun) == 1)
            {
                await Go.Task.WaitAsync(ct);
            }

            http.RequestAborted.ThrowIfCancellationRequested();
            Written++;
            return Results.Created("/api/v1/orders/1", new { n = 1 });
        }
    }

    /// <summary>Sends the request and goes away while it runs. The test server ends the call of the client only with the request, so nobody waits for it here.</summary>
    private static async Task GoneAsync(HttpClient client, Write write, string key)
    {
        using var leave = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _ = client.SendAsync(Post(key, "{}"), leave.Token);
        await Eventually.UntilAsync(() => write.Begun == 1, because: "the write runs", ct: Ct);
        await leave.CancelAsync();
    }

    [Fact]
    public async Task API_U_130_A_client_that_goes_away_ends_nothing_and_its_key_gets_the_answer()
    {
        var write = new Write();
        await using var host = await ApiHost.StartAsync(app => app.MapPost("/api/v1/orders", write.RunAsync).RequireAuthentication().Idempotent().WithName("Orders_Create"));
        using var client = host.ClientFor();

        await GoneAsync(client, write, "k");
        await ProblemOf(await client.SendAsync(Post("k", "{}"), Ct), HttpStatusCode.Conflict, "api.idempotency.in_progress");
        write.Go.SetResult();
        await Eventually.UntilAsync(() => write.Written == 1, because: "the write ends", ct: Ct);

        HttpResponseMessage? again = null;
        await Eventually.UntilAsync(async () => (again = await client.SendAsync(Post("k", "{}"), Ct)).StatusCode != HttpStatusCode.Conflict, because: "the answer is kept", ct: Ct);
        again!.StatusCode.ShouldBe(HttpStatusCode.Created);
        again.Headers.GetValues("Idempotent-Replayed").ShouldBe(["true"]);
        (await again.Content.ReadAsStringAsync(Ct)).ShouldBe("{\"n\":1}");
        (write.Begun, write.Written).ShouldBe((1, 1));
    }

    [Fact]
    public async Task API_U_130_A_node_that_stops_ends_the_work_without_a_client_and_the_key_stays_taken()
    {
        var write = new Write();
        await using var host = await ApiHost.StartAsync(app => app.MapPost("/api/v1/orders", write.RunAsync).RequireAuthentication().Idempotent().WithName("Orders_Create"));
        using var client = host.ClientFor();

        await GoneAsync(client, write, "k");
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

        HttpResponseMessage? again = null;
        await Eventually.UntilAsync(async () => (again = await client.SendAsync(Post("k", "{}"), Ct)).StatusCode != HttpStatusCode.Conflict, because: "the work is ended", ct: Ct);
        await ProblemOf(again!, HttpStatusCode.InternalServerError, "common.internal");
        (write.Begun, write.Written).ShouldBe((1, 0));
    }

    [Fact]
    public async Task API_U_130_A_node_that_stops_lets_a_request_finish_whose_client_waits()
    {
        var write = new Write();
        await using var host = await ApiHost.StartAsync(app => app.MapPost("/api/v1/orders", write.RunAsync).RequireAuthentication().Idempotent().WithName("Orders_Create"));
        using var client = host.ClientFor();

        var first = client.SendAsync(Post("k", "{}"), Ct);
        await Eventually.UntilAsync(() => write.Begun == 1, because: "the write runs", ct: Ct);
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        write.Go.SetResult();

        (await first).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task API_U_129_A_body_that_does_not_arrive_is_no_work_begun_and_leaves_no_key()
    {
        var write = new Write();
        write.Go.SetResult();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await ApiHost.StartAsync(
            app => app.MapPost("/api/v1/orders", write.RunAsync).RequireAuthentication().Idempotent().WithName("Orders_Create"),
            before: app => app.Use(async (HttpContext http, RequestDelegate next) =>
            {
                try
                {
                    await next(http);
                }
                finally
                {
                    ended.TrySetResult();
                }
            }));
        using var client = host.ClientFor();

        using var leave = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var body = new HalfBody();
        body.Headers.ContentType = new("application/json");
        using var half = Post("k", "{}");
        half.Content = body;
        _ = client.SendAsync(half, leave.Token);
        await body.Half.WaitAsync(Ct);
        await leave.CancelAsync();
        await ended.Task.WaitAsync(TestTimeouts.Default, Ct);
        body.Gone.SetResult();
        write.Begun.ShouldBe(0);

        var again = await client.SendAsync(Post("k", "{}"), Ct);
        (again.StatusCode, again.Headers.Contains("Idempotent-Replayed")).ShouldBe((HttpStatusCode.Created, false));
        write.Written.ShouldBe(1);
    }

    private sealed class HalfBody : HttpContent
    {
        private readonly TaskCompletionSource _half = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Half => _half.Task;

        public TaskCompletionSource Gone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await stream.WriteAsync("{"u8.ToArray(), cancellationToken);
            await stream.FlushAsync(cancellationToken);
            _half.TrySetResult();
            await Gone.Task;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class CollisionException(string? state = "40P01", bool passes = false) : System.Data.Common.DbException("planned: " + state)
    {
        public override bool IsTransient => passes;

        public override string? SqlState => state;
    }

    [Fact]
    public async Task API_U_098_A_repeatable_request_has_the_same_operation_id_for_the_same_user_path_and_key()
    {
        await using var host = await ApiHost.StartAsync(app =>
            app.MapPost("/api/v1/doors/{id}/close", (HttpContext c) => Results.Text(c.OperationId()?.ToString("N") ?? "none"))
                .RequireAuthentication().Repeatable().WithName("Doors_Close"));
        using var client = host.ClientFor();
        using var other = host.ClientFor();

        var id = await AskAsync(client, "1", "key-1");
        (await AskAsync(client, "1", "key-1")).ShouldBe(id);
        string[] ids = [id, await AskAsync(client, "1", "key-2"), await AskAsync(client, "2", "key-1"), await AskAsync(other, "1", "key-1")];
        ids.Distinct().Count().ShouldBe(4);
        ids.ShouldAllBe(i => i.Length == 32);
        (await AskAsync(client, "1", null)).ShouldBe("none");

        static async Task<string> AskAsync(HttpClient client, string door, string? key)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/doors/{door}/close");
            if (key is not null)
            {
                request.Headers.Add("Idempotency-Key", key);
            }

            using var response = await client.SendAsync(request, Ct);
            return await response.Content.ReadAsStringAsync(Ct);
        }
    }

    [Fact]
    public async Task API_U_013_Idempotency_replay_returns_the_stored_response_with_header()
    {
        var counter = new Counter();
        await using var host = await ApiHost.StartAsync(app =>
            app.MapPost("/api/v1/orders", counter.InvokeAsync).RequireAuthentication().Idempotent().WithName("Orders_CreateOrder"));
        using var client = host.ClientFor();

        using var first = Post("key-1", "{\"a\":1}");
        var r1 = await client.SendAsync(first, Ct);
        using var second = Post("key-1", "{\"a\":1}");
        var r2 = await client.SendAsync(second, Ct);

        r1.StatusCode.ShouldBe(HttpStatusCode.Created);
        r2.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await r2.Content.ReadAsStringAsync(Ct)).ShouldBe(await r1.Content.ReadAsStringAsync(Ct));
        r2.Headers.Location.ShouldBe(r1.Headers.Location);
        r2.Headers.GetValues("Idempotent-Replayed").ShouldBe(["true"]);
        r1.Headers.Contains("Idempotent-Replayed").ShouldBeFalse();
        counter.Calls.ShouldBe(1);

        // Another user's key is independent; an invalid key is refused.
        using var other = host.ClientFor();
        using var third = Post("key-1", "{\"a\":1}");
        (await other.SendAsync(third, Ct)).Headers.Contains("Idempotent-Replayed").ShouldBeFalse();
        using var bad = Post("bad key!", "{}");
        await ProblemOf(await client.SendAsync(bad, Ct), HttpStatusCode.BadRequest, "api.idempotency.key_invalid");
    }

    [Fact]
    public async Task API_U_014_Idempotency_key_reuse_with_another_body_answers_422()
    {
        var counter = new Counter();
        await using var host = await ApiHost.StartAsync(app =>
            app.MapPost("/api/v1/orders", counter.InvokeAsync).RequireAuthentication().Idempotent().WithName("Orders_CreateOrder"));
        using var client = host.ClientFor();

        using var first = Post("key-2", "{\"a\":1}");
        await client.SendAsync(first, Ct);
        using var second = Post("key-2", "{\"a\":2}");

        await ProblemOf(await client.SendAsync(second, Ct), HttpStatusCode.UnprocessableEntity, "api.idempotency.mismatch");
        counter.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task API_U_015_Concurrent_duplicate_answers_409_in_progress()
    {
        var counter = new Counter { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var host = await ApiHost.StartAsync(app =>
            app.MapPost("/api/v1/orders", counter.InvokeAsync).RequireAuthentication().Idempotent().WithName("Orders_CreateOrder"));
        using var client = host.ClientFor();

        using var first = Post("key-3", "{}");
        var running = client.SendAsync(first, Ct);
        await Eventually.UntilAsync(() => counter.Calls > 0, because: "the first request runs", ct: Ct);

        using var duplicate = Post("key-3", "{}");
        await ProblemOf(await client.SendAsync(duplicate, Ct), HttpStatusCode.Conflict, "api.idempotency.in_progress");
        counter.Gate.SetResult();
        (await running).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task API_U_016_Idempotency_records_purged_after_24_hours()
    {
        var time = Kernel.Testing.TestTime.CreateProvider();
        var store = new InMemoryIdempotencyStore(time);
        using var purge = new IdempotencyPurgeService(store, time);
        var request = new IdempotencyRequest(UserId.New(), "k", "POST", "/x", "hash");
        (await store.BeginAsync(request, Ct)).Kind.ShouldBe(IdempotencyBeginKind.Started);
        await store.CompleteAsync(request, new StoredResponse(201, [], new Dictionary<string, string>(), time.GetUtcNow()), Ct);

        time.Advance(TimeSpan.FromHours(23));
        (await purge.PurgeOnceAsync(Ct)).ShouldBe(0);
        (await store.BeginAsync(request, Ct)).Kind.ShouldBe(IdempotencyBeginKind.Replay);

        time.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMilliseconds(1));
        (await purge.PurgeOnceAsync(Ct)).ShouldBe(1);
        (await store.BeginAsync(request, Ct)).Kind.ShouldBe(IdempotencyBeginKind.Started);
    }
}
