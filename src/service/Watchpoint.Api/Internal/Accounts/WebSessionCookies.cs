using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Api.Internal.Accounts;

/// <summary>
/// The refresh token of the web client (spec IDN §6.3, WEB §4): only in a cookie that no script can read, never in an answer. A second cookie, which the page
/// can read, holds a value derived from the token; the page sends it back in <see cref="CsrfHeader"/>. Only <see cref="Read"/> takes the token from a request,
/// and only the refresh calls it: a cookie never says who sends any other request.
/// </summary>
internal static class WebSessionCookies
{
    /// <summary>The refresh token. <c>__Host-</c>: the browser keeps it only when it is <c>Secure</c>, without a domain and with the path <c>/</c>.</summary>
    public const string RefreshToken = "__Host-wp_rt";

    /// <summary>The value the page sends back in <see cref="CsrfHeader"/>.</summary>
    public const string Csrf = "__Host-wp_csrf";

    /// <summary>The header of a refresh.</summary>
    public const string CsrfHeader = "X-Watchpoint-Csrf";

    /// <summary>Gives the browser the token. Both cookies end with the browser session, and at the latest the server refuses the token.</summary>
    /// <param name="http">The request.</param>
    /// <param name="token">The refresh token.</param>
    public static void Set(HttpContext http, string token)
    {
        http.Response.Cookies.Append(RefreshToken, token, Options(readable: false));
        http.Response.Cookies.Append(Csrf, CsrfOf(token), Options(readable: true));
    }

    /// <summary>Takes both cookies back.</summary>
    /// <param name="http">The request.</param>
    public static void Clear(HttpContext http)
    {
        http.Response.Cookies.Delete(RefreshToken, Options(readable: false));
        http.Response.Cookies.Delete(Csrf, Options(readable: true));
    }

    /// <summary>The refresh token of a request that the web client's own page sent.</summary>
    /// <param name="http">The request.</param>
    /// <param name="token">The token.</param>
    /// <param name="error"><c>identity.refresh.invalid</c> without a cookie, <c>identity.csrf.invalid</c> when another page can have sent it.</param>
    /// <returns><see langword="true"/> when there is one.</returns>
    public static bool Read(HttpContext http, [NotNullWhen(true)] out string? token, [NotNullWhen(false)] out Error? error)
    {
        token = null;
        error = null;
        if (http.Request.Cookies[RefreshToken] is not { Length: > 0 } sent)
        {
            error = IdentityErrors.RefreshInvalid();
            return false;
        }

        if (FromAnotherSite(http.Request) || !Matches(http.Request.Headers[CsrfHeader].ToString(), CsrfOf(sent)))
        {
            error = IdentityErrors.CsrfInvalid();
            return false;
        }

        token = sent;
        return true;
    }

    // Set by the browser itself. The address the browser used is not compared: behind a proxy the node does not know it.
    private static bool FromAnotherSite(HttpRequest request) =>
        request.Headers["Sec-Fetch-Site"].ToString() is { Length: > 0 } site && !string.Equals(site, "same-origin", StringComparison.OrdinalIgnoreCase);

    private static bool Matches(string sent, string expected) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(sent), Encoding.UTF8.GetBytes(expected));

    /// <summary>Derived from the token, so that a cookie set by somebody else never fits, and nothing is stored.</summary>
    private static string CsrfOf(string token) => Base64Url.EncodeToString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(token), "watchpoint-csrf"u8));

    private static CookieOptions Options(bool readable) => new()
    {
        HttpOnly = !readable,
        Secure = true,
        SameSite = SameSiteMode.Strict,
        Path = "/",
        IsEssential = true,
    };
}
