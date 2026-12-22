using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal;
using Watchpoint.Cluster.Tests.Support;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.Cluster.Tests;

/// <summary>The nodes clients reconnect to after a node loss (spec CLU §7 step 5, §10; CLU-U-053, CLU-U-054).</summary>
[Trait("layer", "U")]
[Trait("spec", "CLU")]
public sealed class ClientReconnectTests
{
    private static readonly TimeSpan _step = TimeSpan.FromSeconds(2);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_U_053_The_public_node_list_has_the_https_addresses_of_the_active_front_nodes_only()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var front = new TestNode(cluster, clock);
        var frontToo = new TestNode(cluster, clock, roles: new HashSet<NodeRole> { NodeRole.Front, NodeRole.Pipeline });
        var backend = new TestNode(cluster, clock, roles: new HashSet<NodeRole> { NodeRole.Integration, NodeRole.Pipeline });
        await TestNodes.RunAsync(clock, [front, frontToo, backend], rounds: 3, _step, Ct);

        var list = new ClusterClientNodeList(backend.Membership);
        var expected = new[] { front, frontToo }.OrderBy(n => n.Identity.Name, StringComparer.Ordinal).ThenBy(n => n.Id.Value).Select(n => n.Identity.Endpoints[0]).ToList();
        list.Nodes.Select(n => n.Url).ShouldBe(expected, "every node gives the same list, in name order, https only");
        list.Nodes.ShouldAllBe(n => n.Url.Scheme == "https" && n.Roles.Contains("front"));
        new ClusterClientNodeList(front.Membership).Nodes.Select(n => n.Url).ShouldBe(expected);

        // The anonymous endpoint serves the same list, and nothing internal (no ids, no nats routes, no load).
        var services = new ServiceCollection().AddLogging().AddSingleton<IClientNodeList>(list).BuildServiceProvider();
        var body = await InvokeAsync(services, ClusterEndpoints.ListPublicNodes);
        var nodes = body.GetProperty("nodes").EnumerateArray().ToList();
        nodes.Select(n => n.GetProperty("url").GetString()).ShouldBe(expected.Select(u => u.ToString()));
        nodes.ShouldAllBe(n => string.Join(',', n.EnumerateObject().Select(p => p.Name).Order()) == "roles,url");

        // A single node (no cluster module) has none: clients keep the address they use.
        var single = await InvokeAsync(new ServiceCollection().AddLogging().BuildServiceProvider(), ClusterEndpoints.ListPublicNodes);
        single.GetProperty("nodes").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task CLU_U_054_A_lost_or_isolated_node_leaves_the_client_list_and_returns_when_it_is_back()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var a = new TestNode(cluster, clock);
        var b = new TestNode(cluster, clock);
        var c = new TestNode(cluster, clock);
        await TestNodes.RunAsync(clock, [a, b, c], rounds: 3, _step, Ct);
        var seenByB = new ClusterClientNodeList(b.Membership);
        seenByB.Nodes.Count.ShouldBe(3);

        // A crashes: once unreachable, clients that refresh their list on B no longer get it.
        await TestNodes.RunAsync(clock, [b, c], rounds: 6, _step, Ct);
        seenByB.Nodes.Select(n => n.Url).ShouldBe(
            new[] { b, c }.OrderBy(n => n.Identity.Name, StringComparer.Ordinal).ThenBy(n => n.Id.Value).Select(n => n.Identity.Endpoints[0]));

        // C is cut from the majority: it isolates itself (its own API is read-only) and the others stop listing it.
        c.Isolated = true;
        await TestNodes.RunAsync(clock, [a, b, c], rounds: 7, _step, Ct);
        c.Membership.HasQuorum.ShouldBeFalse();
        seenByB.Nodes.Select(n => n.Url).ShouldNotContain(c.Identity.Endpoints[0], string.Join(";", b.Membership.Members.Select(m => $"{m.Name}={m.State}")));
        seenByB.Nodes.Select(n => n.Url).ShouldContain(a.Identity.Endpoints[0], "A came back");

        c.Isolated = false;
        await TestNodes.RunAsync(clock, [a, b, c], rounds: 3, _step, Ct);
        seenByB.Nodes.Count.ShouldBe(3);
    }

    private static async Task<JsonElement> InvokeAsync(IServiceProvider services, Func<HttpContext, IResult> handler)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Response.Body = new MemoryStream();
        await handler(context).ExecuteAsync(context);
        context.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(context.Response.Body);
        return document.RootElement.Clone();
    }
}
