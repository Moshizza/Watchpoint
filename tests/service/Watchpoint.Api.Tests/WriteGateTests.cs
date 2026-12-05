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
