using System.Security.Cryptography;
using System.Text;

namespace Watchpoint.Cluster.Contracts;

/// <summary>
/// The exchange of a join (spec CLU §4), the same code on both sides. The new node proves the token with an HMAC over its request. The answer is encrypted
/// with AES-256-GCM under a key from an ephemeral ECDH agreement <b>and</b> the token (HKDF-SHA256): neither who reads the connection nor who answers in
/// place of the cluster can open or make one. It belongs to one request, whose bytes are part of the key.
/// </summary>
public static class JoinCrypto
{
    private static readonly byte[] _request = Encoding.ASCII.GetBytes("watchpoint-cluster-join-request-v2");
    private static readonly byte[] _answer = Encoding.ASCII.GetBytes("watchpoint-cluster-join-answer-v2");

    /// <summary>The proof that a node knows the token, for exactly this request.</summary>
    /// <param name="token">The token.</param>
    /// <param name="payload">The request as sent.</param>
    /// <returns>The proof.</returns>
    public static byte[] Prove(JoinToken token, ReadOnlySpan<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(token);
        return Mac(token.Key, _request, token.Id, payload);
    }

    /// <summary>Opens the answer.</summary>
    /// <param name="wrapped">The answer.</param>
    /// <param name="own">The key pair whose public key was in the request.</param>
    /// <param name="token">The token.</param>
    /// <param name="payload">The request as sent.</param>
    /// <returns>The bundle; the caller clears it.</returns>
    /// <exception cref="CryptographicException">Not the answer of this cluster to this request.</exception>
    public static byte[] Unwrap(WrappedJoinBundle wrapped, ECDiffieHellman own, JoinToken token, ReadOnlySpan<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(wrapped);
        ArgumentNullException.ThrowIfNull(own);
        ArgumentNullException.ThrowIfNull(token);
        using var sender = ECDiffieHellman.Create();
        sender.ImportSubjectPublicKeyInfo(wrapped.EphemeralPublicKey, out _);
        var key = DeriveKey(own, sender.PublicKey, token.Key, token.Id, payload);
        try
        {
            var plain = new byte[wrapped.Ciphertext.Length];
            using var aes = new AesGcm(key, AesGcm.TagByteSizes.MaxSize);
            aes.Decrypt(wrapped.Nonce, wrapped.Ciphertext, wrapped.Tag, plain, token.Id.ToByteArray());
            return plain;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>Whether a proof is right; takes the same time whatever is wrong.</summary>
    internal static bool Verify(ReadOnlySpan<byte> tokenKey, Guid tokenId, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> proof) =>
        CryptographicOperations.FixedTimeEquals(Mac(tokenKey, _request, tokenId, payload), proof);

    /// <summary>Encrypts a bundle for the node that sent a request.</summary>
    internal static WrappedJoinBundle Wrap(ReadOnlySpan<byte> bundle, ECDiffieHellman recipient, ReadOnlySpan<byte> tokenKey, Guid tokenId, ReadOnlySpan<byte> payload)
    {
        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var key = DeriveKey(ephemeral, recipient.PublicKey, tokenKey, tokenId, payload);
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(AesGcm.NonceByteSizes.MaxSize);
            var ciphertext = new byte[bundle.Length];
            var tag = new byte[AesGcm.TagByteSizes.MaxSize];
            using var aes = new AesGcm(key, tag.Length);
            aes.Encrypt(nonce, bundle, ciphertext, tag, tokenId.ToByteArray());
            return new WrappedJoinBundle(ephemeral.ExportSubjectPublicKeyInfo(), nonce, ciphertext, tag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>Reads the ECDH key of a request: P-256 only.</summary>
    /// <returns>The key, or <see langword="null"/>.</returns>
    internal static ECDiffieHellman? ReadPublicKey(byte[]? spki)
    {
        if (spki is null)
        {
            return null;
        }

        var key = ECDiffieHellman.Create();
        try
        {
            key.ImportSubjectPublicKeyInfo(spki, out var read);
            if (read == spki.Length && key.ExportParameters(false).Curve.Oid.Value == ECCurve.NamedCurves.nistP256.Oid.Value)
            {
                return key;
            }
        }
        catch (CryptographicException)
        {
            // Not a key.
        }

        key.Dispose();
        return null;
    }

    private static byte[] Mac(ReadOnlySpan<byte> key, byte[] purpose, Guid id, ReadOnlySpan<byte> payload)
    {
        using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        mac.AppendData(purpose);
        mac.AppendData(id.ToByteArray());
        mac.AppendData(payload);
        return mac.GetHashAndReset();
    }

    private static byte[] DeriveKey(ECDiffieHellman own, ECDiffieHellmanPublicKey other, ReadOnlySpan<byte> tokenKey, Guid tokenId, ReadOnlySpan<byte> payload)
    {
        var shared = own.DeriveRawSecretAgreement(other);
        var salt = Mac(tokenKey, _answer, tokenId, payload);
        var key = new byte[32];
        try
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, key, salt, _answer);
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
            CryptographicOperations.ZeroMemory(salt);
        }
    }
}
