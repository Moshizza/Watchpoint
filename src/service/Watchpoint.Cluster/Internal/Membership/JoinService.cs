using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Kv;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Cluster.Internal.Membership;

/// <summary>A join token as shown once to the administrator: <c>&lt;id&gt;.&lt;secret&gt;</c>.</summary>
/// <param name="Id">The token id.</param>
/// <param name="Value">The full token to give to <c>wpctl cluster join</c>.</param>
/// <param name="ExpiresAt">When it expires.</param>
internal sealed record IssuedJoinToken(Guid Id, string Value, DateTimeOffset ExpiresAt);

/// <summary>A stored join token: only the hash of its secret.</summary>
internal sealed record JoinTokenRecord(Guid Id, byte[] SecretHash, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, Guid? CreatedBy);

/// <summary>
/// Join tokens (spec CLU §4): created on any node, valid 15 minutes, single use; stored in the KV bucket
/// <c>wp_join_tokens</c> so that any node can redeem them. Only the SHA-256 of the secret is stored. Redeeming deletes
/// the token with a compare-and-set, so two concurrent joins with one token cannot both succeed.
/// </summary>
internal sealed class JoinService(IClusterKv tokens, TimeProvider time)
{
    /// <summary>The validity of a join token.</summary>
    public static readonly TimeSpan Validity = TimeSpan.FromMinutes(15);

    /// <summary>Creates a token.</summary>
    /// <param name="createdBy">The administrator, for the audit.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The token, or <c>cluster.no_quorum</c>.</returns>
    public async Task<Result<IssuedJoinToken>> CreateAsync(Guid? createdBy, CancellationToken ct)
    {
        var id = Guid.CreateVersion7();
        var secret = RandomNumberGenerator.GetBytes(32);
        var now = time.GetUtcNow();
        var record = new JoinTokenRecord(id, SHA256.HashData(secret), now, now + Validity, createdBy);
        try
        {
            await tokens.CreateAsync(id.ToString("D"), JsonSerializer.SerializeToUtf8Bytes(record, ClusterJsonContext.Default.JoinTokenRecord), ct)
                .ConfigureAwait(false);
        }
        catch (KvUnavailableException)
        {
            return ClusterErrors.NoQuorum();
        }

        return new IssuedJoinToken(id, id.ToString("N") + "." + Base64Url(secret), record.ExpiresAt);
    }

    /// <summary>Redeems a token: valid, not expired, not used; it cannot be used again.</summary>
    /// <param name="token">The token as issued.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The token record, <c>cluster.join.token_invalid</c>, or <c>cluster.no_quorum</c>.</returns>
    public async Task<Result<JoinTokenRecord>> RedeemAsync(string token, CancellationToken ct)
    {
        if (!TryParse(token, out var id, out var secret))
        {
            return ClusterErrors.JoinTokenInvalid();
        }

        try
        {
            var entry = await tokens.GetAsync(id.ToString("D"), ct).ConfigureAwait(false);
            if (entry is null || entry.Deleted)
            {
                return ClusterErrors.JoinTokenInvalid();
            }

            var record = JsonSerializer.Deserialize(entry.Value.Span, ClusterJsonContext.Default.JoinTokenRecord);
            if (record is null || !CryptographicOperations.FixedTimeEquals(record.SecretHash, SHA256.HashData(secret)))
            {
                return ClusterErrors.JoinTokenInvalid();
            }

            // Single use: whoever deletes the revision read first wins.
            await tokens.DeleteAsync(entry.Key, entry.Revision, ct).ConfigureAwait(false);
            return time.GetUtcNow() >= record.ExpiresAt ? ClusterErrors.JoinTokenInvalid() : record;
        }
        catch (KvConflictException)
        {
            return ClusterErrors.JoinTokenInvalid();
        }
        catch (KvUnavailableException)
        {
            return ClusterErrors.NoQuorum();
        }
        catch (JsonException)
        {
            return ClusterErrors.JoinTokenInvalid();
        }
    }

    private static bool TryParse(string token, out Guid id, out byte[] secret)
    {
        id = Guid.Empty;
        secret = [];
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        var dot = token.IndexOf('.', StringComparison.Ordinal);
        if (dot != 32 || !Guid.TryParseExact(token.AsSpan(0, dot), "N", out id))
        {
            return false;
        }

        try
        {
            secret = Convert.FromBase64String(FromBase64Url(token[(dot + 1)..]));
            return secret.Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string FromBase64Url(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        return s.PadRight(s.Length + ((4 - (s.Length % 4)) % 4), '=');
    }
}

/// <summary>A secrets bundle encrypted for one joining node.</summary>
/// <param name="EphemeralPublicKey">The sender's ephemeral P-256 public key (SubjectPublicKeyInfo).</param>
/// <param name="Nonce">The AES-GCM nonce.</param>
/// <param name="Ciphertext">The encrypted bundle.</param>
/// <param name="Tag">The AES-GCM tag.</param>
internal sealed record WrappedSecretsBundle(byte[] EphemeralPublicKey, byte[] Nonce, byte[] Ciphertext, byte[] Tag);

/// <summary>
/// The cluster secrets bundle exchange at join (spec CLU §4): the joining node sends a fresh ECDH P-256 public key with
/// its token; the answering node derives a key from an ephemeral ECDH agreement (HKDF-SHA256, salt = join token id) and
/// encrypts the bundle (master key, signing keys) with AES-256-GCM. Only the holder of the joining node's private key
/// can open it, and the token id binds the bundle to the join.
/// </summary>
internal static class SecretsBundleCrypto
{
    private static readonly byte[] _info = Encoding.ASCII.GetBytes("watchpoint-cluster-join-v1");

    /// <summary>Encrypts a bundle for a joining node.</summary>
    /// <param name="bundle">The bundle bytes.</param>
    /// <param name="recipientPublicKey">The joining node's public key (SubjectPublicKeyInfo).</param>
    /// <param name="joinTokenId">The join token id.</param>
    /// <returns>The wrapped bundle.</returns>
    public static WrappedSecretsBundle Wrap(ReadOnlySpan<byte> bundle, byte[] recipientPublicKey, Guid joinTokenId)
    {
        using var recipient = ECDiffieHellman.Create();
        recipient.ImportSubjectPublicKeyInfo(recipientPublicKey, out _);
        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var key = DeriveKey(ephemeral, recipient.PublicKey, joinTokenId);
        var nonce = RandomNumberGenerator.GetBytes(AesGcm.NonceByteSizes.MaxSize);
        var ciphertext = new byte[bundle.Length];
        var tag = new byte[AesGcm.TagByteSizes.MaxSize];
        using (var aes = new AesGcm(key, tag.Length))
        {
            aes.Encrypt(nonce, bundle, ciphertext, tag, joinTokenId.ToByteArray());
        }

        CryptographicOperations.ZeroMemory(key);
        return new WrappedSecretsBundle(ephemeral.ExportSubjectPublicKeyInfo(), nonce, ciphertext, tag);
    }

    /// <summary>Opens a bundle with the joining node's private key.</summary>
    /// <param name="wrapped">The wrapped bundle.</param>
    /// <param name="recipient">The joining node's key pair.</param>
    /// <param name="joinTokenId">The join token id.</param>
    /// <returns>The bundle bytes.</returns>
    /// <exception cref="CryptographicException">Not for this key or token, or altered.</exception>
    public static byte[] Unwrap(WrappedSecretsBundle wrapped, ECDiffieHellman recipient, Guid joinTokenId)
    {
        ArgumentNullException.ThrowIfNull(wrapped);
        ArgumentNullException.ThrowIfNull(recipient);
        using var sender = ECDiffieHellman.Create();
        sender.ImportSubjectPublicKeyInfo(wrapped.EphemeralPublicKey, out _);
        var key = DeriveKey(recipient, sender.PublicKey, joinTokenId);
        var plain = new byte[wrapped.Ciphertext.Length];
        try
        {
            using var aes = new AesGcm(key, wrapped.Tag.Length);
            aes.Decrypt(wrapped.Nonce, wrapped.Ciphertext, wrapped.Tag, plain, joinTokenId.ToByteArray());
            return plain;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] DeriveKey(ECDiffieHellman own, ECDiffieHellmanPublicKey other, Guid joinTokenId)
    {
        var shared = own.DeriveRawSecretAgreement(other);
        try
        {
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, joinTokenId.ToByteArray(), _info);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
        }
    }
}
