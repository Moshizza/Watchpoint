using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Tests.Support;
using Watchpoint.Identity.Contracts;
using Xunit;

namespace Watchpoint.Api.Tests;

/// <summary>Token responses carry the nodes clients reconnect to after a node loss (spec CLU §10; CLU-U-055).</summary>
[Trait("layer", "U")]
[Trait("spec", "CLU")]
public sealed class ClusterNodeListTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_U_055_A_signed_in_response_lists_the_front_nodes_and_a_single_node_lists_none()
    {
        var nodes = new FakeNodes(new ClientNode(new Uri("https://a.example:8443"), ["front", "pipeline"]), new ClientNode(new Uri("https://b.example:8443"), ["front"]));
        await using (var host = await ApiHost.StartAsync(_ => { }, services: s => Register(s).AddSingleton<IClientNodeList>(nodes)))
        {
            var body = await ExchangeAsync(host);
            body.GetProperty("accessToken").GetString().ShouldBe("access");
            var listed = body.GetProperty("nodes").EnumerateArray().ToList();
            listed.Select(n => n.GetProperty("url").GetString()).ShouldBe(["https://a.example:8443/", "https://b.example:8443/"]);
            listed[0].GetProperty("roles").EnumerateArray().Select(r => r.GetString()).ShouldBe(["front", "pipeline"]);

            // The list is read per response: a node lost meanwhile is gone from the next sign-in or refresh.
            nodes.Current = [nodes.Current[1]];
            (await ExchangeAsync(host)).GetProperty("nodes").GetArrayLength().ShouldBe(1);
        }

        await using var single = await ApiHost.StartAsync(_ => { }, services: s => Register(s));
        (await ExchangeAsync(single)).GetProperty("nodes").GetArrayLength().ShouldBe(0);
    }

    private static IServiceCollection Register(IServiceCollection services) => services
        .AddSingleton<IOidcSignIn>(new ExternalSignInEndpointTests.FakeOidc())
        .AddSingleton<IIdentityProviderStore>(new ExternalSignInEndpointTests.FakeProviderStore());

    private static async Task<JsonElement> ExchangeAsync(ApiHost host)
    {
        using var response = await host.Client.PostAsJsonAsync("/api/v1/auth/oidc/exchange", new { exchangeCode = "x", clientKind = "desktop", clientInstanceId = "d-1" }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();
    }

    private sealed class FakeNodes(params ClientNode[] nodes) : IClientNodeList
    {
        public ClientNode[] Current { get; set; } = nodes;

        public IReadOnlyList<ClientNode> Nodes => Current;
    }
}
