using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Identity.Internal.Oidc;

/// <summary>A pending OIDC sign-in between start and callback (spec IDN §9 step 1).</summary>
internal sealed record OidcState(Guid ProviderId, ClientContext Client, string Redirect, string CallbackUrl, string CodeVerifier, string Nonce, DateTimeOffset ExpiresAt);

/// <summary>A signed-in external user waiting for the client's exchange (spec IDN §9 step 3).</summary>
internal sealed record OidcExchange(Guid ProviderId, UserId User, ClientContext Client, DateTimeOffset ExpiresAt);

/// <summary>
/// In-memory store of OIDC states (10 min) and exchange codes (60 s): random 32 bytes (base64url), kept by SHA-256 only,
/// single use, bounded in number. The callback and the exchange must reach the node that started the sign-in (a cluster
/// routes them with the same affinity as the other pending sign-in tokens).
/// </summary>
internal sealed class OidcStateStore
{
    internal static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan ExchangeLifetime = TimeSpan.FromSeconds(60);
    internal const int MaxPending = 10_000;

    private readonly ConcurrentDictionary<string, OidcState> _states = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, OidcExchange> _exchanges = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;

    public OidcStateStore(TimeProvider clock) => _clock = clock ?? throw new ArgumentNullException(nameof(clock));

    /// <summary>A new random value: 32 bytes, base64url (also used for nonces and PKCE verifiers).</summary>
    public static string NewRandom() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));

    /// <summary>The PKCE S256 challenge of a verifier (RFC 7636 §4.2).</summary>
    public static string Challenge(string verifier) => Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    /// <summary>Stores a state; null when too many sign-ins are pending.</summary>
    public string? AddState(Func<DateTimeOffset, OidcState> create)
    {
        var now = _clock.GetUtcNow();
        Sweep(_states, s => s.ExpiresAt, now);
        if (_states.Count >= MaxPending)
        {
            return null;
        }

        var state = NewRandom();
        _states[Hash(state)] = create(now + StateLifetime);
        return state;
    }

    /// <summary>Takes a state out (single use); null when unknown, used or expired.</summary>
    public OidcState? TakeState(string? state)
    {
        if (string.IsNullOrEmpty(state) || state.Length > 128 || !_states.TryRemove(Hash(state), out var entry))
        {
            return null;
        }

        return entry.ExpiresAt > _clock.GetUtcNow() ? entry : null;
    }

    /// <summary>Stores an exchange code; null when too many are pending.</summary>
    public string? AddExchange(Guid providerId, UserId user, ClientContext client)
    {
        var now = _clock.GetUtcNow();
        Sweep(_exchanges, e => e.ExpiresAt, now);
        if (_exchanges.Count >= MaxPending)
        {
            return null;
        }

        var code = NewRandom();
        _exchanges[Hash(code)] = new OidcExchange(providerId, user, client, now + ExchangeLifetime);
        return code;
    }

    /// <summary>Takes an exchange code out (single use, whoever presents it); null when unknown, used or expired.</summary>
    public OidcExchange? TakeExchange(string? code)
    {
        if (string.IsNullOrEmpty(code) || code.Length > 128 || !_exchanges.TryRemove(Hash(code), out var entry))
        {
            return null;
        }

        return entry.ExpiresAt > _clock.GetUtcNow() ? entry : null;
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static void Sweep<T>(ConcurrentDictionary<string, T> map, Func<T, DateTimeOffset> expiresAt, DateTimeOffset now)
    {
        if (map.Count < 256)
        {
            return;
        }

        foreach (var (key, value) in map)
        {
            if (expiresAt(value) <= now)
            {
                map.TryRemove(key, out _);
            }
        }
    }
}
