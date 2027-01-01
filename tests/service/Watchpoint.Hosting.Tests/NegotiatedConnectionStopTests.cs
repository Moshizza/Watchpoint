using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Metrics;
using Shouldly;
using Watchpoint.Host;
using Watchpoint.Testing.Logging;
using Xunit;

namespace Watchpoint.Hosting.Tests;

/// <summary>The node stops in the moment a client opens the live connection it asked for (HST §6.3, #1006).</summary>
[Trait("layer", "U")]
[Trait("spec", "HST")]
public sealed class NegotiatedConnectionStopTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    [Fact]
    public async Task HST_U_093_A_live_connection_that_opens_while_the_node_stops_is_no_error()
    {
        using var logs = new LogCollector();
        await using var app = Program.ComposeForInspection(services =>
        {
            services.AddLogging(logging => logging.AddProvider(logs));
            services.AddOpenTelemetry().WithMetrics(Program.ConfigureMetrics);
        });
        app.Services.GetRequiredService<MeterProvider>(); // measures from now on, as in a running node
        var token = await NegotiateAsync(app);

        // ASP.NET Core reads the transport of a connection it closes, takes it off its list and reads the transport again. A client that opens the connection in
        // between makes the two differ. No test can hit that moment from outside, so the second half is called here with what the first one read.
        var manager = app.Services.GetRequiredService(typeof(HttpConnectionDispatcherOptions).Assembly.GetType("Microsoft.AspNetCore.Http.Connections.Internal.HttpConnectionManager", throwOnError: true)!);
        var remove = manager.GetType().GetMethod("RemoveConnection", Any)!;
        object?[] found = [token, null];
        manager.GetType().GetMethod("TryGetConnection", Any)!.Invoke(manager, found).ShouldBe(true);
        found[1]!.GetType().GetProperty("TransportType", Any)!.SetValue(found[1], HttpTransportType.WebSockets);

        var others = 0;
        var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
        using var first = lifetime.ApplicationStopping.Register(() => others++);
        using var closing = lifetime.ApplicationStopping.Register(() =>
            remove.Invoke(manager, BindingFlags.DoNotWrapExceptions, null, [token, HttpTransportType.None, Enum.Parse(remove.GetParameters()[2].ParameterType, "AppShutdown")], null));
        using var last = lifetime.ApplicationStopping.Register(() => others++);
        lifetime.StopApplication();

        others.ShouldBe(2, "the other listeners hear of the stop");
        manager.GetType().GetMethod("TryGetConnection", Any)!.Invoke(manager, [token, null]).ShouldBe(false);
        logs.Entries.Where(e => e.Level >= LogLevel.Error).Select(e => $"{e.RenderedMessage} {e.Exception}").ShouldBeEmpty();
    }

    /// <summary>What a client does first; returns the token it opens the connection with.</summary>
    private static async Task<string> NegotiateAsync(IEndpointRouteBuilder app)
    {
        var negotiate = app.DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText!.EndsWith("/negotiate", StringComparison.Ordinal));
        await using var scope = app.ServiceProvider.CreateAsyncScope();
        using var body = new MemoryStream();
        var request = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        request.Request.Method = HttpMethods.Post;
        request.Request.QueryString = new QueryString("?negotiateVersion=1");
        request.Response.Body = body;
        await negotiate.RequestDelegate!(request);
        request.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
        return JsonDocument.Parse(body.ToArray()).RootElement.GetProperty("connectionToken").GetString()!;
    }
}
