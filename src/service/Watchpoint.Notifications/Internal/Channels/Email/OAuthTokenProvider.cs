using System.Net.Http.Json;
using System.Text.Json;
using Watchpoint.Kernel.Ids;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Notifications.Internal.Channels.Email;

/// <summary>
/// OAuth2 access tokens for SMTP (spec NOT §8.1): client credentials, or a refresh token (rotated tokens are stored back in SEC); provider
/// endpoints for <c>microsoft365</c> and <c>google</c>, or the configured endpoint for <c>generic</c>. Tokens are cached until a minute before
/// they expire.
/// </summary>
internal sealed class OAuthTokenProvider(HttpClient http, ISecretVault vault, SecretOwner owner, TimeProvider time) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public static string Endpoint(OAuthSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.Provider switch
        {
            "microsoft365" => settings.TokenEndpoint ?? $"https://login.microsoftonline.com/{settings.TenantId ?? "organizations"}/oauth2/v2.0/token",
            "google" => settings.TokenEndpoint ?? "https://oauth2.googleapis.com/token",
            _ => settings.TokenEndpoint ?? throw new InvalidOperationException("A generic OAuth2 provider needs a token endpoint."),
        };
    }

    public static string Scope(OAuthSettings settings) => settings.Scope ?? settings.Provider switch
    {
        "microsoft365" => settings.RefreshToken is null ? "https://outlook.office365.com/.default" : "https://outlook.office.com/SMTP.Send offline_access",
        "google" => "https://mail.google.com/",
        _ => string.Empty,
    };

    /// <summary>Gets a valid access token, from the cache or the token endpoint.</summary>
    public async Task<string> GetAsync(OAuthSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_token is not null && time.GetUtcNow() < _expires)
            {
                return _token;
            }

            var form = new Dictionary<string, string> { ["client_id"] = settings.ClientId };
            if (Scope(settings) is { Length: > 0 } scope)
            {
                form["scope"] = scope;
            }

            if (settings.ClientSecret is { } clientSecret)
            {
                form["client_secret"] = await ReadAsync(clientSecret, ct).ConfigureAwait(false);
            }

            if (settings.RefreshToken is { } refresh)
            {
                form["grant_type"] = "refresh_token";
                form["refresh_token"] = await ReadAsync(refresh, ct).ConfigureAwait(false);
            }
            else
            {
                form["grant_type"] = "client_credentials";
            }

            using var content = new FormUrlEncodedContent(form);
            using var response = await http.PostAsync(new Uri(Endpoint(settings)), content, ct).ConfigureAwait(false);
            var body = await response.Content.ReadFromJsonAsync(NotificationsJson.Default.JsonElement, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || !body.TryGetProperty("access_token", out var token) || token.GetString() is not { } access)
            {
                throw new InvalidOperationException($"OAuth2 token endpoint answered {(int)response.StatusCode}.");
            }

            var lifetime = body.TryGetProperty("expires_in", out var e) && e.ValueKind == JsonValueKind.Number ? e.GetInt32() : 3600;
            _token = access;
            _expires = time.GetUtcNow().AddSeconds(Math.Max(0, lifetime - 60));
            if (settings.RefreshToken is { } current && body.TryGetProperty("refresh_token", out var rotated) && rotated.GetString() is { Length: > 0 } next)
            {
                await vault.ReplaceAsync(current, owner, System.Text.Encoding.UTF8.GetBytes(next), null, ct).ConfigureAwait(false);
            }

            return access;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _gate.Dispose();
        http.Dispose();
    }

    /// <summary>Forgets the cached token (after an authentication failure).</summary>
    public void Invalidate() => _token = null;

    private async Task<string> ReadAsync(SecretId id, CancellationToken ct)
    {
        var read = await vault.ReadAsync(id, owner, "notifications.smtp.oauth2", ct).ConfigureAwait(false);
        if (!read.TryGetValue(out var value, out var error))
        {
            throw new InvalidOperationException("Secret unavailable: " + error.Code.Value);
        }

        using (value)
        {
            return value.UseAsString(s => s);
        }
    }
}
