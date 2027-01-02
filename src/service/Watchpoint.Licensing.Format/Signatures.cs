using NSec.Cryptography;

namespace Watchpoint.Licensing.Format;

/// <summary>Ed25519 sign/verify of the canonical JSON bytes of a licence or request document payload (spec LIC §4).</summary>
public static class Signatures
{
    private static readonly SignatureAlgorithm _algorithm = SignatureAlgorithm.Ed25519;

    /// <summary>Signs <paramref name="payload"/> with a raw 32-byte Ed25519 private key.</summary>
    /// <param name="payload">The canonical JSON bytes of the payload (see <see cref="CanonicalJson.CanonicalizeToUtf8"/>).</param>
    /// <param name="rawPrivateKey">The raw 32-byte Ed25519 private key.</param>
    /// <returns>The signature bytes.</returns>
    public static byte[] Sign(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> rawPrivateKey)
    {
        using var key = Key.Import(_algorithm, rawPrivateKey, KeyBlobFormat.RawPrivateKey);
        return _algorithm.Sign(key, payload);
    }

    /// <summary>
    /// Verifies that <paramref name="signature"/> is a valid Ed25519 signature of <paramref name="payload"/> by
    /// <paramref name="rawPublicKey"/>.
    /// </summary>
    /// <param name="payload">The canonical JSON bytes of the payload.</param>
    /// <param name="signature">The signature bytes.</param>
    /// <param name="rawPublicKey">The raw 32-byte Ed25519 public key.</param>
    /// <returns><see langword="true"/> when the signature is valid.</returns>
    public static bool Verify(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> rawPublicKey)
    {
        if (!PublicKey.TryImport(_algorithm, rawPublicKey, KeyBlobFormat.RawPublicKey, out var publicKey) || publicKey is null)
        {
            return false;
        }

        return _algorithm.Verify(publicKey, payload, signature);
    }

    /// <summary>The public half of a raw private key.</summary>
    /// <param name="rawPrivateKey">The raw 32-byte Ed25519 private key.</param>
    /// <returns>The raw 32-byte public key.</returns>
    public static byte[] PublicKeyOf(ReadOnlySpan<byte> rawPrivateKey)
    {
        using var key = Key.Import(_algorithm, rawPrivateKey, KeyBlobFormat.RawPrivateKey);
        return key.PublicKey.Export(KeyBlobFormat.RawPublicKey);
    }

    /// <summary>A new Ed25519 key pair, as raw 32-byte keys.</summary>
    /// <returns>The public key and the private key; the caller keeps the private key secret.</returns>
    public static (byte[] PublicKey, byte[] PrivateKey) NewKeyPair()
    {
        using var key = Key.Create(_algorithm, new KeyCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport });
        return (key.Export(KeyBlobFormat.RawPublicKey), key.Export(KeyBlobFormat.RawPrivateKey));
    }
}
