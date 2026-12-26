using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Watchpoint.Licensing.Format;

namespace Watchpoint.Portal.Signer;

/// <summary>
/// A signing key in a file, for tests and for setting up. The key is split in three shares of which two give it back (Shamir over
/// GF(256)), and each share is encrypted with the passphrase of one person.
/// </summary>
internal static class KeyFile
{
    private const string Format = "watchpoint-signing-key/1";
    private const int Shares = 3;
    private const int Needed = 2;
    private const int Iterations = 600_000;
    private const int ShortestPassphrase = 12;
    private const int TagLength = 16;

    private sealed record Content(string Format, string KeyId, byte[] PublicKey, IReadOnlyList<Share> Shares);

    private sealed record Share(byte X, byte[] Salt, byte[] Nonce, byte[] Data);

    /// <summary>Makes a new key. Returns the text of the file and the public key.</summary>
    public static (string File, byte[] PublicKey) Create(string keyId, IReadOnlyList<string> passphrases)
    {
        if (passphrases.Distinct(StringComparer.Ordinal).Count() != Shares || passphrases.Any(p => p.Length < ShortestPassphrase))
        {
            throw new ArgumentException($"There must be {Shares} different passphrases of at least {ShortestPassphrase} characters.", nameof(passphrases));
        }

        var (publicKey, privateKey) = Signatures.NewKeyPair();
        var slope = RandomNumberGenerator.GetBytes(privateKey.Length);
        var shares = passphrases.Select((passphrase, i) =>
        {
            // The share of x is key + slope · x, for every byte.
            var x = (byte)(i + 1);
            var plain = privateKey.Select((k, at) => (byte)(k ^ Multiply(slope[at], x))).ToArray();
            var (salt, nonce, data) = (RandomNumberGenerator.GetBytes(16), RandomNumberGenerator.GetBytes(12), new byte[plain.Length + TagLength]);
            using var aes = new AesGcm(FromPassphrase(passphrase, salt), TagLength);
            aes.Encrypt(nonce, plain, data.AsSpan(..plain.Length), data.AsSpan(plain.Length..), Bound(keyId, x));
            return new Share(x, salt, nonce, data);
        }).ToList();
        CryptographicOperations.ZeroMemory(privateKey);
        return (JsonSerializer.Serialize(new Content(Format, keyId, publicKey, shares), JsonSerializerOptions.Web), publicKey);
    }

    public static (string KeyId, byte[] PrivateKey) Open(string file, IReadOnlyList<string> passphrases)
    {
        var content = JsonSerializer.Deserialize<Content>(file, JsonSerializerOptions.Web);
        if (content?.Format != Format)
        {
            throw new InvalidDataException("This is no signing key file.");
        }

        var open = content.Shares
            .Select(share => (share.X, Plain: passphrases.Distinct(StringComparer.Ordinal).Select(p => Decrypt(content.KeyId, share, p)).FirstOrDefault(plain => plain is not null)))
            .Where(share => share.Plain is not null).DistinctBy(share => share.X).Take(Needed).ToList();
        if (open is not [var (x1, y1), var (x2, y2)])
        {
            throw new InvalidDataException($"The key file needs {Needed} of its {Shares} passphrases.");
        }

        // The line through two points, at 0. In GF(256) minus is plus, which is XOR.
        var over = Inverse((byte)(x1 ^ x2));
        var key = y1!.Select((y, at) => (byte)(Multiply(Multiply(y, x2), over) ^ Multiply(Multiply(y2![at], x1), over))).ToArray();
        var probe = "probe"u8.ToArray();
        return Signatures.Verify(probe, Signatures.Sign(probe, key), content.PublicKey) ? (content.KeyId, key) : throw new InvalidDataException("The key file is damaged.");
    }

    private static byte[]? Decrypt(string keyId, Share share, string passphrase)
    {
        try
        {
            var plain = new byte[share.Data.Length - TagLength];
            using var aes = new AesGcm(FromPassphrase(passphrase, share.Salt), TagLength);
            aes.Decrypt(share.Nonce, share.Data.AsSpan(..plain.Length), share.Data.AsSpan(plain.Length..), plain, Bound(keyId, share.X));
            return plain;
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }
    }

    private static byte[] FromPassphrase(string passphrase, byte[] salt) => Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, Iterations, HashAlgorithmName.SHA512, 32);

    private static byte[] Bound(string keyId, byte x) => Encoding.UTF8.GetBytes($"{Format}|{keyId}|{x}");

    private static byte Multiply(byte a, byte b)
    {
        var product = 0;
        for (var (x, y) = ((int)a, (int)b); y > 0; y >>= 1)
        {
            product ^= -(y & 1) & x;
            x = (x << 1) ^ (-(x >> 7) & 0x11B);
        }

        return (byte)product;
    }

    // a^254 = a^-1
    private static byte Inverse(byte a) => Enumerable.Range(0, 254).Aggregate((byte)1, (power, _) => Multiply(power, a));
}
