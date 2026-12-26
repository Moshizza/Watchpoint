using System.Collections.Concurrent;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Portal.Accounts;
using Xunit;
using static Watchpoint.Portal.Tests.ReviewTests;

namespace Watchpoint.Portal.Tests;

/// <summary>What the portal tells the company's collector (spec LPT §11).</summary>
public sealed class TelemetryTests(PortalDatabase database)
{
    private static readonly string[] _expected = ["portal.requests", "Submitted", "Approved", "portal.review.duration", "portal.signer.answers", "Unavailable"];

    [Fact]
    public async Task LPT_U_104_Metrics_and_traces_say_what_happened_and_never_to_whom()
    {
        await using var collector = await CollectorAsync();
        var received = collector.Services.GetRequiredService<ConcurrentDictionary<string, string>>();
        var endpoint = collector.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        Guid id;
        string installation;
        await using (var portal = await PortalHarness.StartAsync(database, new() { ["Portal:Telemetry:Endpoint"] = endpoint, ["Portal:Mail:Host"] = "" }))
        {
            using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
            var (site, request) = await SiteAsync(portal, await portal.AddOrganisationAsync(OrganisationKind.Customer));
            (id, installation) = (request, site.InstallationId);
            await site.AnswerAsync(id);
            await team.StatusAsync(HttpMethod.Get, $"requests?installation={installation}");
            await IssuingTests.ApproveAsync(team, id);
        }

        var metrics = received.Single(r => r.Key.Contains("Metrics", StringComparison.Ordinal)).Value;
        _expected.ShouldAllBe(name => metrics.Contains(name));
        var traces = received.Single(r => r.Key.Contains("Trace", StringComparison.Ordinal)).Value;
        traces.ShouldContain("/api/v1/requests/{id:guid}");
        foreach (var text in new[] { metrics, traces })
        {
            text.ShouldNotContain(id.ToString());
            text.ShouldNotContain(installation);
            text.ShouldNotContain("@example.com");
        }
    }

    /// <summary>Keeps the bytes of every call as text; an empty message is a good answer in gRPC.</summary>
    private static async Task<WebApplication> CollectorAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(System.Net.IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddSingleton(new ConcurrentDictionary<string, string>());
        var app = builder.Build();
        app.Run(async context =>
        {
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body, context.RequestAborted);
            var text = Encoding.Latin1.GetString(body.ToArray());
            context.RequestServices.GetRequiredService<ConcurrentDictionary<string, string>>().AddOrUpdate(context.Request.Path, text, (_, before) => before + text);
            context.Response.ContentType = "application/grpc";
            context.Response.DeclareTrailer("grpc-status");
            await context.Response.Body.WriteAsync(new byte[5], context.RequestAborted);
            context.Response.AppendTrailer("grpc-status", "0");
        });
        await app.StartAsync(PortalHarness.Ct);
        return app;
    }
}
