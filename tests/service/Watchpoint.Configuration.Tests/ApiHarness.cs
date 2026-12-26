using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Testing.Identity;
using Xunit;

namespace Watchpoint.Configuration.Tests;

/// <summary>
/// The configuration REST API (T3.02d) on a test server: the API pipeline (authentication with fake tokens, client kind,
/// versioning, problem details) in front of the services of a <see cref="PublishHarness"/>.
/// </summary>
internal sealed class ApiHarness : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly FakeTokens _tokens;

    private ApiHarness(WebApplication app, FakeTokens tokens, PublishHarness publish)
    {
        _app = app;
        _tokens = tokens;
        Publish = publish;
        Server = app.GetTestServer();
    }

    public static JsonSerializerOptions Json => ApiJson.Options;

    public PublishHarness Publish { get; }

    public ConfigHarness Config => Publish.Config;

    public TestServer Server { get; }

    public IServiceProvider Services => _app.Services;

    public IEnumerable<Microsoft.AspNetCore.Http.Endpoint> Endpoints =>
        ((Microsoft.AspNetCore.Routing.IEndpointRouteBuilder)_app).DataSources.SelectMany(d => d.Endpoints);

    public static async Task<ApiHarness> StartAsync(ConfigurationSettings? settings = null, params IConfigurableObjectType[] extra)
    {
        var publish = new PublishHarness(settings, extra);
        var config = publish.Config;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var tokens = new FakeTokens();
        var services = builder.Services;
        services.AddSingleton<TimeProvider>(publish.Time);
        services.AddSingleton<ITokenService>(tokens);
        services.AddSingleton<ISessionRegistry>(new NoSessions());
        services.AddSingleton(config.Settings);
        services.AddSingleton<IConfigObjectTypeRegistry>(config.Types);
        services.AddSingleton<IConfigurationAuthorizer>(config.Authorizer);
        services.AddSingleton<IDraftRepository>(config.Stored);
        services.AddSingleton(config.Feed);
        services.AddSingleton<IDraftService>(config.Drafts);
        services.AddSingleton<IDraftPublisher>(publish.Publisher);
        services.AddSingleton<IVersionService>(publish.Versions);
        services.AddSingleton<IConfigObjectNames>(new Internal.Versions.ConfigObjectNames(config.Types, config.Authorizer, publish.Store));
        services.AddSingleton<ILockService>(config.Locks);
        services.AddSingleton<IUserNames>(new FakeUserNames((ConfigHarness.Alice, "Alice Martin")));
        services.AddSingleton<IImportExportService>(config.ImportExport);
        services.AddWatchpointApi(builder.Configuration, new SystemInfo(Guid.CreateVersion7(), "node-1", "development", "1.0.0", [], []), isProduction: false);
        var app = builder.Build();
        app.UseWatchpointApi();
        app.MapWatchpointApi();
        app.MapConfigurationEndpoints();
        await app.StartAsync();
        return new ApiHarness(app, tokens, publish);
    }

    /// <summary>A client signed in as <paramref name="user"/> (Alice by default) from the desktop client, or from another client kind.</summary>
    public HttpClient Client(UserId? user = null, ClientKind kind = ClientKind.Desktop)
    {
        var client = Server.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _tokens.Issue(user ?? ConfigHarness.Alice, kind));
        return client;
    }

    public static StringContent Body(object value) => new(JsonSerializer.Serialize(value, Json), System.Text.Encoding.UTF8, "application/json");

    /// <summary>Sends a request with <c>If-Match</c> set to <paramref name="version"/>.</summary>
    public static Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, long? version, object? body = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = body is null ? null : Body(body) };
        if (version is { } v)
        {
            request.Headers.IfMatch.Add(new EntityTagHeaderValue("\"" + v.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\""));
        }

        return client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    public static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Json, TestContext.Current.CancellationToken);

    /// <summary>The <c>code</c> of a problem response.</summary>
    public static async Task<string> CodeAsync(HttpResponseMessage response) => (await ReadAsync(response)).GetProperty("code").GetString()!;

    public static long ETag(HttpResponseMessage response) => ApiRequest.ParseETag(response.Headers.ETag?.Tag) ?? -1;

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        Publish.Dispose();
    }

    private sealed class FakeTokens : ITokenService
    {
        private readonly Dictionary<string, AccessTokenClaims> _issued = new(StringComparer.Ordinal);

        public string Issue(UserId user, ClientKind kind)
        {
            var token = "tok-" + Guid.NewGuid().ToString("N");
            var now = DateTimeOffset.UtcNow;
            lock (_issued)
            {
                _issued[token] = new AccessTokenClaims(user, SessionId.New(), kind, null, false, "en", "urn:test", "watchpoint", now.AddMinutes(-1), now.AddHours(1), token);
            }

            return token;
        }

        public (string Token, DateTimeOffset ExpiresAt) IssueAccessToken(Session session, User user) => throw new NotSupportedException();

        public Task<Result<AccessTokenClaims>> ValidateAccessTokenAsync(string jwt)
        {
            lock (_issued)
            {
                return Task.FromResult(_issued.TryGetValue(jwt, out var claims) ? Result.Success(claims) : (Result<AccessTokenClaims>)IdentityErrors.TokenInvalid());
            }
        }
    }

    private sealed class NoSessions : ISessionRegistry
    {
        public IReadOnlyList<Session> ListActive(SessionQuery query) => [];

        public Task<Result<Session>> GetAsync(SessionId id, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> RevokeAsync(SessionId id, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RevokeAllAsync(UserId user, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RevokeWhereAsync(Func<Session, bool> predicate, string reason, CancellationToken ct) => throw new NotSupportedException();

        public bool IsRevoked(SessionId id) => false;

        public void Touch(SessionId id)
        {
        }
    }
}
