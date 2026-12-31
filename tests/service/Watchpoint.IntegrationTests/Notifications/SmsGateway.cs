using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Watchpoint.Notifications.Internal;

namespace Watchpoint.IntegrationTests.Notifications;

/// <summary>An SMS provider on a loopback port: takes every message and keeps it.</summary>
internal sealed class SmsGateway : IAsyncDisposable
{
    private readonly WebApplication _app;

    private SmsGateway(WebApplication app) => _app = app;

    /// <summary>The messages taken, with the <c>X-Key</c> header under <c>key</c>.</summary>
    public ConcurrentQueue<JsonNode> Taken { get; } = new();

    /// <summary>Gets or sets what the provider waits for before it answers.</summary>
    public Task Answers { get; set; } = Task.CompletedTask;

    /// <summary>The settings of a channel for this provider, without its secrets.</summary>
    public SmsSettings Settings => new("generic", Url: _app.Urls.Single() + "/send", AllowHttp: true, Authentication: "header", AuthHeader: "X-Key",
        BodyTemplate: """{"to":"{{to}}","text":"{{text}}","id":"{{id}}"}""", SuccessPath: "status", SuccessValues: ["queued"], IdPath: "ref", CallbackUrl: "https://wp.example.com");

    public static async Task<SmsGateway> StartAsync(CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var gateway = new SmsGateway(app);
        app.MapPost("/send", async (HttpContext http) =>
        {
            var message = (await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted))!;
            message["key"] = http.Request.Headers["X-Key"].ToString();
            gateway.Taken.Enqueue(message);
            await gateway.Answers;
            return Results.Text("""{"status":"queued","ref":"G1"}""", "application/json");
        });
        await app.StartAsync(ct);
        return gateway;
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}
