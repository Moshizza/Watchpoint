using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.CheckIn;
using Watchpoint.Portal.Notifications;
using Watchpoint.Portal.SignIn;
using Watchpoint.Portal.Storage;
using Xunit;

namespace Watchpoint.Portal.Tests;

/// <summary>The whole portal in memory on a database of its own, with a clock that the test moves.</summary>
internal sealed class PortalHarness : IAsyncDisposable
{
    public const string Address = "https://licensing.example.com";
    public const string Password = "correct horse battery";
    private readonly DirectoryInfo _keys = Directory.CreateTempSubdirectory("wp-portal-");
    private readonly WebApplication _app;
    private readonly string _portal;
    private Func<HttpMessageHandler>? _outside;

    private PortalHarness(string owner, string portal, Dictionary<string, string?> settings, Action<IServiceCollection>? services, string? pages = null)
    {
        Owner = owner;
        _portal = portal;
        _app = PortalApp.Build(pages is null ? [] : ["--webroot", pages], builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Portal"] = portal,
                ["Portal:PublicUrl"] = Address,
                ["Portal:KeysFolder"] = _keys.FullName,
                ["Portal:SignInsPerMinute"] = "10000",
                ["Portal:RequestsPerMinute"] = "100000",
                ["Portal:SiteRequestsPerHour"] = "10000",
                ["Portal:Mail:Host"] = "mail.example.com",
            });
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Portal:CheckIn:KeyId"] = AnswerKeyId, ["Portal:CheckIn:Key"] = Convert.ToBase64String(_answers.PrivateKey) });
            builder.Services.AddSingleton(new ProductAnswerReader(Read));
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Services.AddSingleton<TimeProvider>(Time);
            builder.Services.AddSingleton<IMailSender>(Mails);
            builder.Services.AddSingleton<IStartupFilter, PeerFilter>();
            services?.Invoke(builder.Services);
        });
    }

    public const string AnswerKeyId = "answer-test-run";
    private readonly (byte[] PublicKey, byte[] PrivateKey) _answers = Signatures.NewKeyPair();

    /// <summary>Reads an answer to a check-in as a site does.</summary>
    public Result<CheckInAnswer> Read(string body) => Read(body, Convert.ToBase64String(_answers.PublicKey));

    public static Result<CheckInAnswer> Read(string body, string publicKey) =>
        CheckInAnswerDocument.Verify(body, new TrustedKeys([new EmbeddedKey(AnswerKeyId, Convert.FromBase64String(publicKey), null, null)], forLicences: false));

    public string Owner { get; }

    public FakeTimeProvider Time { get; } = new(TimeProvider.System.GetUtcNow());

    public MailBox Mails { get; } = new();

    public IServiceProvider Services => _app.Services;

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<PortalHarness> StartAsync(PortalDatabase database, Dictionary<string, string?>? settings = null, Action<IServiceCollection>? services = null, string? pages = null)
    {
        var (owner, portal) = await database.CreateAsync(Ct);
        var harness = new PortalHarness(owner, portal, settings ?? [], services, pages);
        await DatabaseSetup.VerifyAsync(harness.Services, Ct);
        await harness._app.StartAsync(Ct);
        return harness;
    }

    /// <summary>
    /// For a portal that runs somewhere else: requests go there, and what a test prepares goes into its database. The one in memory does
    /// not start.
    /// </summary>
    public static PortalHarness Outside(string owner, string portal, Func<HttpMessageHandler> server) => new(owner, portal, [], null) { _outside = server };

    public HttpMessageHandler Server => _outside?.Invoke() ?? _app.GetTestServer().CreateHandler();

    public Browser Browser() => new(Server);

    /// <summary>Works on the database with the portal's own login.</summary>
    public async Task<T> WithDbAsync<T>(Func<PortalDbContext, Task<T>> work)
    {
        await using var scope = Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<PortalDbContext>());
    }

    public Task<Organisation> AddOrganisationAsync(OrganisationKind kind, bool requireSecondFactor = false, params Organisation[] customers) => WithDbAsync(async db =>
    {
        var id = Guid.CreateVersion7();
        var organisation = new Organisation { Id = id, Kind = kind, Reference = $"R-{id:N}", Name = $"{kind} {id:N}", RequireSecondFactor = requireSecondFactor, CreatedAt = Time.GetUtcNow() };
        db.Organisations.Add(organisation);
        db.PartnerCustomers.AddRange(customers.Select(c => new PartnerCustomer { PartnerId = id, CustomerId = c.Id }));
        await db.SaveChangesAsync(Ct);
        return organisation;
    });

    public async Task<PortalUser> AddUserAsync(Organisation? organisation, params string[] roles)
    {
        await using var scope = Services.CreateAsyncScope();
        var id = Guid.CreateVersion7();
        var address = $"{id:N}@example.com";
        var user = new PortalUser
        {
            Id = id,
            OrganisationId = organisation?.Id,
            UserName = organisation is null ? $"staff:{id:N}" : address,
            Email = address,
            DisplayName = "Somebody",
            Language = "en",
            CreatedAt = Time.GetUtcNow(),
            Roles = [.. roles.Select(role => new UserRole { Role = role })],
        };
        var users = scope.ServiceProvider.GetRequiredService<UserManager<PortalUser>>();
        var result = organisation is null ? await users.CreateAsync(user) : await users.CreateAsync(user, Password);
        Assert.True(result.Succeeded, string.Join(", ", result.Errors.Select(e => e.Code)));
        return user;
    }

    /// <summary>A browser in which the person is signed in already.</summary>
    public async Task<Browser> SignedInAsync(PortalUser user)
    {
        var value = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        await WithDbAsync(async db =>
        {
            db.Sessions.Add(new PortalSession
            {
                Id = SHA256.HashData(Encoding.ASCII.GetBytes(value)),
                UserId = user.Id,
                Stage = SessionStage.Complete,
                CreatedAt = Time.GetUtcNow(),
                LastSeenAt = Time.GetUtcNow(),
            });
            return await db.SaveChangesAsync(Ct);
        });
        var browser = Browser();
        browser.Cookies.Add(new Uri(Address), new Cookie(SessionStore.Cookie, value) { Secure = true, Path = "/" });
        return browser;
    }

    public async Task<Browser> SignedInAsync(Organisation? organisation, params string[] roles) => await SignedInAsync(await AddUserAsync(organisation, roles));

    public Task<List<string>> AuditAsync(Guid subject) => WithDbAsync(db => db.Audit.Where(a => a.SubjectId == subject).OrderBy(a => a.Id).Select(a => a.Action).ToListAsync(Ct));

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await using (var connection = new NpgsqlConnection(_portal))
        {
            NpgsqlConnection.ClearPool(connection); // the server has a hundred for all tests
        }

        _keys.Delete(recursive: true);
    }
}

/// <summary>Keeps cookies, and sends the antiforgery token with every change like the portal's own pages.</summary>
internal sealed class Browser(HttpMessageHandler server) : IDisposable
{
    private readonly HttpClient _client = new(server) { BaseAddress = new Uri(PortalHarness.Address) };

    public CookieContainer Cookies { get; } = new();

    /// <summary>The address the requests come from.</summary>
    public string Peer { get; init; } = "192.0.2.1";

    /// <summary>The token of a service account; such a client sends no antiforgery token.</summary>
    public string? Token { get; init; }

    /// <summary>What a proxy says about where the request came from.</summary>
    public string? ForwardedFor { get; init; }

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, bool csrf = true)
    {
        using var request = new HttpRequestMessage(method, path.StartsWith("http", StringComparison.Ordinal) || path.StartsWith('/') ? path : "/api/v1/" + path);
        if (method != HttpMethod.Get && csrf && Token is null)
        {
            request.Headers.Add("X-Csrf-Token", (await JsonAsync(HttpMethod.Get, "session")).GetProperty("csrfToken").GetString());
        }

        request.Headers.Add(PeerFilter.Header, Peer);
        if (ForwardedFor is not null)
        {
            request.Headers.Add("X-Forwarded-For", ForwardedFor);
        }

        if (Token is not null)
        {
            request.Headers.Add("Authorization", "Bearer " + Token);
        }

        request.Content = body switch
        {
            null => null,
            string file => new StringContent(file, Encoding.UTF8, path.EndsWith("upload", StringComparison.Ordinal) ? "application/octet-stream" : "text/csv"),
            _ => JsonContent.Create(body),
        };
        var uri = new Uri(_client.BaseAddress!, request.RequestUri!);
        if (Cookies.GetCookieHeader(uri) is { Length: > 0 } cookies)
        {
            request.Headers.Add("Cookie", cookies);
        }

        var response = await _client.SendAsync(request, PortalHarness.Ct);
        foreach (var cookie in response.Headers.TryGetValues("Set-Cookie", out var set) ? set : [])
        {
            Cookies.SetCookies(uri, cookie);
        }

        return response;
    }

    public async Task<HttpStatusCode> StatusAsync(HttpMethod method, string path, object? body = null)
    {
        using var response = await SendAsync(method, path, body);
        return response.StatusCode;
    }

    public async Task<JsonElement> JsonAsync(HttpMethod method, string path, object? body = null)
    {
        using var response = await SendAsync(method, path, body);
        var text = await response.Content.ReadAsStringAsync(PortalHarness.Ct);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    /// <summary>The status and the code of a refusal.</summary>
    public async Task<(HttpStatusCode Status, string? Code)> RefusalAsync(HttpMethod method, string path, object? body = null)
    {
        using var response = await SendAsync(method, path, body);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(PortalHarness.Ct);
        return (response.StatusCode, problem.TryGetProperty("code", out var code) ? code.GetString() : null);
    }

    public async Task<string?> StageAsync() => (await JsonAsync(HttpMethod.Get, "session")).GetProperty("stage").GetString();

    public void Dispose() => _client.Dispose();
}

/// <summary>Keeps the e-mails instead of sending them.</summary>
internal sealed class MailBox : IMailSender
{
    private readonly BlockingCollection<Mail> _mails = [];

    /// <summary>The mail server is away.</summary>
    public bool Away { get; set; }

    /// <summary>The mail server answers only when this is done.</summary>
    public Task Slow { get; set; } = Task.CompletedTask;

    public async Task SendAsync(Mail mail, CancellationToken ct)
    {
        await Slow.WaitAsync(ct);
        if (Away)
        {
            throw new IOException("away");
        }

        _mails.Add(mail, ct);
    }

    public int Count => _mails.Count;

    public Mail? TryTake(TimeSpan wait) => _mails.TryTake(out var mail, (int)wait.TotalMilliseconds, PortalHarness.Ct) ? mail : null;

    public Mail Take() => _mails.TryTake(out var mail, 10_000, PortalHarness.Ct) ? mail : throw new InvalidOperationException("No e-mail came.");

    /// <summary>Waits for the next e-mail and returns it with the user and the token of its link.</summary>
    public (Mail Mail, Guid UserId, string Token) Next()
    {
        var mail = Take();
        var link = mail.Body.Split('\n').Single(line => line.StartsWith("https://", StringComparison.Ordinal));
        var parts = new Uri(link).Fragment.TrimStart('#').Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
        return (mail, Guid.Parse(parts["user"]), parts["token"]);
    }
}

/// <summary>Gives the requests of the in-memory server the address that a test wants.</summary>
internal sealed class PeerFilter : IStartupFilter
{
    public const string Header = "X-Test-Peer";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((context, rest) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(context.Request.Headers[Header].ToString());
            return rest(context);
        });
        next(app);
    };
}
