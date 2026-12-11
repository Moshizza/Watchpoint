using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Watchpoint.Testing.Containers;

/// <summary>
/// A Keycloak server (<see cref="ContainerImages.Keycloak"/>, development mode, plain HTTP) with one imported realm, for the
/// OIDC sign-in tests (spec IDN-I-009, IDN-I-010). <see cref="SignInAsync"/> plays the browser on its login page. Not
/// shared: each test class starts its own.
/// </summary>
public sealed partial class KeycloakContainer : IAsyncDisposable
{
    private readonly IContainer _container;
    private readonly string _realm;

    private KeycloakContainer(IContainer container, string realm)
    {
        _container = container;
        _realm = realm;
    }

    /// <summary>The realm's issuer (<c>http://host:port/realms/&lt;realm&gt;</c>).</summary>
    public string Issuer =>
        string.Create(CultureInfo.InvariantCulture, $"http://{_container.Hostname}:{_container.GetMappedPublicPort(8080)}/realms/{_realm}");

    /// <summary>Starts Keycloak with <paramref name="realmJson"/> imported. Skips the test when Docker is missing.</summary>
    /// <param name="realm">The realm's name (as in the JSON).</param>
    /// <param name="realmJson">The realm export (clients, users, groups).</param>
    /// <param name="options">The fixture options; the defaults when <see langword="null"/>.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The started container; the caller disposes it.</returns>
    public static async Task<KeycloakContainer> StartAsync(string realm, string realmJson, ContainerFixtureOptions? options, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(realm);
        ArgumentNullException.ThrowIfNull(realmJson);
        DockerAvailability.Ensure(options ?? new ContainerFixtureOptions());
        var container = new ContainerBuilder(ContainerImages.Keycloak)
            .WithEnvironment("KC_BOOTSTRAP_ADMIN_USERNAME", "admin")
            .WithEnvironment("KC_BOOTSTRAP_ADMIN_PASSWORD", "Keycloak-Admin-1")
            .WithResourceMapping(Encoding.UTF8.GetBytes(realmJson), $"/opt/keycloak/data/import/{realm}.json")
            .WithCommand("start-dev", "--import-realm")
            .WithPortBinding(8080, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8080).ForPath($"/realms/{realm}/.well-known/openid-configuration")))
            .Build();
        var fixture = new KeycloakContainer(container, realm);
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startup.CancelAfter(TimeSpan.FromMinutes(3));
            await container.StartAsync(startup.Token).ConfigureAwait(false);
        }
        catch
        {
            await fixture.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return fixture;
    }

    /// <summary>
    /// Plays the browser: opens <paramref name="authorizeUrl"/>, posts the login form and returns where Keycloak redirects
    /// (the client's redirect URI with <c>code</c> and <c>state</c>, or <c>error</c>).
    /// </summary>
    /// <param name="authorizeUrl">The authorization request the client built.</param>
    /// <param name="username">The user.</param>
    /// <param name="password">The password.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The redirect.</returns>
    public static async Task<Uri> SignInAsync(Uri authorizeUrl, string username, string password, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(authorizeUrl);
        // Keycloak marks its cookies Secure even on plain HTTP (development mode): a cookie container would not send them
        // back, so they are forwarded by hand.
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
        using var browser = new HttpClient(handler);
        using var page = await browser.GetAsync(authorizeUrl, ct).ConfigureAwait(false);
        var html = await page.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (page.StatusCode is HttpStatusCode.Found or HttpStatusCode.SeeOther)
        {
            return page.Headers.Location!;    // already signed in, or an error sent straight back
        }

        var action = ActionAttribute().Match(LoginForm().Match(html).Value);
        if (!action.Success)
        {
            throw new InvalidOperationException($"No login form ({(int)page.StatusCode}): {html[..Math.Min(html.Length, 2000)]}");
        }

        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = username, ["password"] = password, ["credentialId"] = "" });
        using var post = new HttpRequestMessage(HttpMethod.Post, new Uri(WebUtility.HtmlDecode(action.Groups[1].Value))) { Content = form };
        if (page.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            post.Headers.Add("Cookie", string.Join("; ", cookies.Select(c => c.Split(';', 2)[0])));
        }

        using var posted = await browser.SendAsync(post, ct).ConfigureAwait(false);
        if (posted.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.SeeOther))
        {
            var body = await posted.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new InvalidOperationException($"Login not accepted ({(int)posted.StatusCode}): {body[..Math.Min(body.Length, 2000)]}");
        }

        return posted.Headers.Location!;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _container.DisposeAsync();

    [GeneratedRegex("<form[^>]*\"kc-form-login\"[^>]*>", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex LoginForm();

    [GeneratedRegex("action=\"([^\"]+)\"", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ActionAttribute();
}
