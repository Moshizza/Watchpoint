using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Watchpoint.Testing.Containers;

/// <summary>
/// A Mailpit SMTP test server (<see cref="ContainerImages.Mailpit"/>): plain SMTP on 1025 (no authentication) and its HTTP API on
/// 8025 to read what arrived (spec NOT-I-001, NOT-I-004). Not shared: each test class starts its own.
/// </summary>
public sealed class MailpitContainer : IAsyncDisposable
{
    private readonly IContainer _container;
    private readonly HttpClient _http;

    private MailpitContainer(IContainer container)
    {
        _container = container;
        _http = new HttpClient { BaseAddress = new Uri($"http://{container.Hostname}:{container.GetMappedPublicPort(8025)}/") };
    }

    /// <summary>The host of the SMTP server.</summary>
    public string Host => _container.Hostname;

    /// <summary>The published SMTP port (1025).</summary>
    public int SmtpPort => _container.GetMappedPublicPort(1025);

    /// <summary>Starts the server; skips the test when Docker is missing.</summary>
    /// <param name="options">The fixture options; the defaults when <see langword="null"/>.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The started container; the caller disposes it.</returns>
    public static async Task<MailpitContainer> StartAsync(ContainerFixtureOptions? options, CancellationToken ct)
    {
        DockerAvailability.Ensure(options ?? new ContainerFixtureOptions());
        var container = new ContainerBuilder(ContainerImages.Mailpit)
            .WithEnvironment("MP_SMTP_AUTH_ACCEPT_ANY", "1")
            .WithEnvironment("MP_SMTP_AUTH_ALLOW_INSECURE", "1")
            .WithPortBinding(1025, true)
            .WithPortBinding(8025, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8025).ForPath("/livez")))
            .Build();
        try
        {
            await container.StartAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await container.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return new MailpitContainer(container);
    }

    /// <summary>The summaries of the messages received, newest first (<c>GET /api/v1/messages</c>).</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The <c>messages</c> array.</returns>
    public async Task<JsonArray> MessagesAsync(CancellationToken ct)
    {
        var page = await _http.GetFromJsonAsync<JsonObject>("api/v1/messages?limit=500", ct).ConfigureAwait(false);
        return page?["messages"]?.AsArray() ?? [];
    }

    /// <summary>One message with its HTML and text bodies, headers summary and attachments (<c>GET /api/v1/message/{id}</c>).</summary>
    /// <param name="id">The Mailpit message id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The message.</returns>
    public async Task<JsonObject> MessageAsync(string id, CancellationToken ct) =>
        (await _http.GetFromJsonAsync<JsonObject>("api/v1/message/" + Uri.EscapeDataString(id), ct).ConfigureAwait(false))!;

    /// <summary>The raw headers of a message (<c>GET /api/v1/message/{id}/headers</c>).</summary>
    /// <param name="id">The Mailpit message id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The headers, each with its values.</returns>
    public async Task<JsonObject> HeadersAsync(string id, CancellationToken ct) =>
        (await _http.GetFromJsonAsync<JsonObject>("api/v1/message/" + Uri.EscapeDataString(id) + "/headers", ct).ConfigureAwait(false))!;

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _container.DisposeAsync().ConfigureAwait(false);
    }
}
