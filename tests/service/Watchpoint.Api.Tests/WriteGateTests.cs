using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Tests.Support;
using Watchpoint.Kernel.Results;
using Xunit;

namespace Watchpoint.Api.Tests;

/// <summary>Read-only API while a write gate refuses, e.g. an isolated cluster node (spec CLU §4, API §4).</summary>
[Trait("layer", "U")]
[Trait("spec", "CLU")]
public sealed class WriteGateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_U_011_Isolated_node_keeps_the_API_up_read_only_with_a_banner_header()
    {
        var gate = new SwitchGate();
        await using var host = await ApiHost.StartAsync(
            app =>
            {
                app.MapGet("/api/v1/tests/thing", () => Results.Ok(new { ok = true })).AllowAnonymous().WithName("Tests_GetThing");
                app.MapPost("/api/v1/tests/thing", () => Results.Ok(new { ok = true })).AllowAnonymous().WithName("Tests_PostThing");
                app.MapPost("/api/v1/auth/tests", () => Results.Ok(new { ok = true })).AllowAnonymous().WithName("Tests_PostAuth");
            },
            services: s => s.AddSingleton<IApiWriteGate>(gate));

        var before = await host.Client.PostAsync("/api/v1/tests/thing", null, Ct);
        before.StatusCode.ShouldBe(HttpStatusCode.OK);
        before.Headers.Contains(IApiWriteGate.ReadOnlyHeader).ShouldBeFalse();

        gate.Refusal = Error.Unavailable("cluster.no_quorum");
        var write = await host.Client.PostAsync("/api/v1/tests/thing", null, Ct);
        await ProblemTests.ProblemOf(write, HttpStatusCode.ServiceUnavailable, "cluster.no_quorum");
        write.Headers.GetValues(IApiWriteGate.ReadOnlyHeader).ShouldBe(["cluster.no_quorum"]);

        var read = await host.Client.GetAsync("/api/v1/tests/thing", Ct);
        read.StatusCode.ShouldBe(HttpStatusCode.OK, "reads stay up");
        read.Headers.GetValues(IApiWriteGate.ReadOnlyHeader).ShouldBe(["cluster.no_quorum"], "the banner");
        (await host.Client.PostAsync("/api/v1/auth/tests", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK, "sign-in still works");

        gate.Refusal = null;
        (await host.Client.PostAsync("/api/v1/tests/thing", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK, "writable again once the quorum is back");
    }

    [Fact]
    public async Task IDN_U_167_A_node_that_cannot_confirm_sessions_leaves_only_the_reads_of_the_operation_side()
    {
        const string Code = "identity.sessions.unconfirmed";
        await using var host = await ApiHost.StartAsync(app =>
        {
            IResult Ok() => Results.Ok(new { ok = true });
            app.MapGet("/api/v1/tests/states", Ok).RequireAuthentication().OperationRead().WithName("Tests_States");
            app.MapPost("/api/v1/tests/states/batch", Ok).RequireAuthentication().OperationRead().WithName("Tests_StatesBatch");
            app.MapGet("/api/v1/tests/users", Ok).RequireAuthentication().WithName("Tests_Users");
            app.MapGet("/api/v1/tests/info", Ok).AllowAnonymous().WithName("Tests_Info");
            app.MapGet("/api/v1/tests/content", Ok).AllowAnonymous().CarriesOwnRight().WithName("Tests_Content");
            app.MapPost("/api/v1/tests/commands", Ok).RequireAuthentication().WithName("Tests_Command");
            app.MapPost("/api/v1/auth/tests/step-up", Ok).RequireAuthentication().WithName("Tests_StepUp");
        });
        using var client = host.ClientFor(admin: true);
        async Task<HttpStatusCode> StatusAsync(HttpClient from, HttpMethod method, string path)
        {
            using var request = new HttpRequestMessage(method, path);
            using var answer = await from.SendAsync(request, Ct);
            return answer.StatusCode;
        }

        (await StatusAsync(client, HttpMethod.Get, "/api/v1/tests/users")).ShouldBe(HttpStatusCode.OK);
        host.Sessions.MayMissRevocations = true;

        (await StatusAsync(client, HttpMethod.Get, "/api/v1/tests/states")).ShouldBe(HttpStatusCode.OK);
        (await StatusAsync(client, HttpMethod.Post, "/api/v1/tests/states/batch")).ShouldBe(HttpStatusCode.OK, "a read sent with POST");
        (await StatusAsync(client, HttpMethod.Get, "/api/v1/tests/states?view=configuration"))
            .ShouldBe(HttpStatusCode.ServiceUnavailable, "it shows more than the operation side");
        (await StatusAsync(client, HttpMethod.Get, "/api/v1/tests/info")).ShouldBe(HttpStatusCode.OK, "anyone may read it");
        (await StatusAsync(client, HttpMethod.Get, "/api/v1/tests/content")).ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await StatusAsync(host.Client, HttpMethod.Get, "/api/v1/tests/content")).ShouldBe(HttpStatusCode.ServiceUnavailable, "a signed address, without a session");
        (await StatusAsync(client, HttpMethod.Post, "/api/v1/tests/commands")).ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await StatusAsync(client, HttpMethod.Post, "/api/v1/auth/tests/step-up")).ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await StatusAsync(client, HttpMethod.Post, "/api/v1/auth/sign-out")).ShouldNotBe(HttpStatusCode.ServiceUnavailable);
        (await StatusAsync(host.Client, HttpMethod.Post, "/api/v1/auth/refresh")).ShouldBe(HttpStatusCode.ServiceUnavailable, "it would continue a revoked session");

        using var administration = await client.GetAsync("/api/v1/tests/users", Ct);
        await ProblemTests.ProblemOf(administration, HttpStatusCode.ServiceUnavailable, Code);
        administration.Headers.GetValues(IApiWriteGate.ReadOnlyHeader).ShouldBe([Code], "the banner");

        host.Sessions.MayMissRevocations = false;
        (await StatusAsync(client, HttpMethod.Post, "/api/v1/tests/commands")).ShouldBe(HttpStatusCode.OK, "the database answers again");
    }

    private sealed class SwitchGate : IApiWriteGate
    {
        private Error? _refusal;

        public Error? Refusal
        {
            get => Volatile.Read(ref _refusal);
            set => Volatile.Write(ref _refusal, value);
        }
    }
}
