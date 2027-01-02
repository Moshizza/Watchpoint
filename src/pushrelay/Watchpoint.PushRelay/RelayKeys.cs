using System.Security.Cryptography;
using Microsoft.Extensions.Options;

namespace Watchpoint.PushRelay;

/// <summary>The keys from the settings, read once. What is wrong with them stops the start: a relay without them answers nobody.</summary>
internal sealed class RelayKeys
{
    private const int KeyLength = 32;
    private const int IdLength = 4;
    private readonly byte[] _encryption;
    private readonly byte[] _lookup;

    public RelayKeys(IOptions<RelayOptions> options)
    {
        Registration = options.Value.RegistrationKeys.ToDictionary(pair => pair.Key, pair => Read(pair.Value, $"PushRelay:RegistrationKeys:{pair.Key}"), StringComparer.Ordinal);
        if (Registration.Count == 0)
        {
            throw new InvalidOperationException("PushRelay:RegistrationKeys has no key: no site could register.");
        }

        var key = Read(options.Value.TokenKey, "PushRelay:TokenKey");
        _encryption = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, KeyLength, info: "device-token/encrypt"u8.ToArray());
        Id = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, IdLength, info: "device-token/id"u8.ToArray());
        _lookup = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, KeyLength, info: "device-token/lookup"u8.ToArray());
    }

    /// <summary>The portal's public keys by id.</summary>
    public IReadOnlyDictionary<string, byte[]> Registration { get; }

    /// <summary>Tells the key of the phones' tokens from another one. What was stored with another key cannot be read.</summary>
    public byte[] Id { get; }

    /// <summary>Encrypts the token of a phone; it can only be read again next to <paramref name="owner"/>.</summary>
    public byte[] Encrypt(byte[] text, byte[] owner)
    {
        using var aes = new AesGcm(_encryption, AesGcm.TagByteSizes.MaxSize);
        var result = new byte[AesGcm.NonceByteSizes.MaxSize + AesGcm.TagByteSizes.MaxSize + text.Length];
        var nonce = result.AsSpan(0, AesGcm.NonceByteSizes.MaxSize);
        RandomNumberGenerator.Fill(nonce);
        aes.Encrypt(nonce, text, result.AsSpan(nonce.Length + AesGcm.TagByteSizes.MaxSize), result.AsSpan(nonce.Length, AesGcm.TagByteSizes.MaxSize), owner);
        return result;
    }

    public byte[] Decrypt(byte[] stored, byte[] owner)
    {
        using var aes = new AesGcm(_encryption, AesGcm.TagByteSizes.MaxSize);
        var head = AesGcm.NonceByteSizes.MaxSize + AesGcm.TagByteSizes.MaxSize;
        var text = new byte[stored.Length - head];
        aes.Decrypt(stored.AsSpan(0, AesGcm.NonceByteSizes.MaxSize), stored.AsSpan(head), stored.AsSpan(AesGcm.NonceByteSizes.MaxSize, AesGcm.TagByteSizes.MaxSize), text, owner);
        return text;
    }

    /// <summary>The same for the same token, and of no use to somebody who has only the database.</summary>
    public byte[] Lookup(byte[] text) => HMACSHA256.HashData(_lookup, text);

    private static byte[] Read(string value, string name)
    {
        var key = new byte[KeyLength + 1];
        return Convert.TryFromBase64String(value.Trim(), key, out var length) && length == KeyLength
            ? key[..KeyLength]
            : throw new InvalidOperationException($"{name} must be a key of {KeyLength} bytes in base64.");
    }
}
