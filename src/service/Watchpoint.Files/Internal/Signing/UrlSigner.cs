using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Files.Internal.Signing;

/// <summary>
/// HMAC-SHA256 over everything an address says (spec FIL §6.2). The key is in the vault, one per month; the previous one is
/// still accepted, so an address signed just before the change works until it expires.
/// </summary>
internal sealed class UrlSigner(ISecretVault vault, TimeProvider time) : IDisposable
{
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromMinutes(15);
    private const string Prefix = "files-url-";
    private static readonly SecretOwner _owner = new("Files", null);
    private readonly ConcurrentDictionary<string, byte[]> _keys = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<(string KeyId, string Signature)> SignAsync(string content, CancellationToken ct)
    {
        var keyId = Month(time.GetUtcNow());
        var key = await KeyAsync(keyId, create: true, ct).ConfigureAwait(false);
        return (keyId, Sign(key!, keyId, content));
    }

    public async Task<bool> VerifyAsync(string keyId, string content, string signature, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (keyId != Month(now) && keyId != Month(now.AddMonths(-1)))
        {
            return false;
        }

        var key = await KeyAsync(keyId, create: false, ct).ConfigureAwait(false);
        return key is not null && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Sign(key, keyId, content)), Encoding.ASCII.GetBytes(signature));
    }

    public void Dispose() => _gate.Dispose();

    private static string Month(DateTimeOffset at) => at.UtcDateTime.ToString("yyyyMM", CultureInfo.InvariantCulture);

    private static string Sign(byte[] key, string keyId, string content) =>
        Base64Url.EncodeToString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(keyId + "\n" + content)));

    private async Task<byte[]?> KeyAsync(string keyId, bool create, CancellationToken ct)
    {
        if (_keys.TryGetValue(keyId, out var cached))
        {
            return cached;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var name = Prefix + keyId;
            var existing = (await vault.ListAsync(_owner, ct).ConfigureAwait(false)).Where(m => m.Name == name).MinBy(m => m.Id.Value);
            if (existing is null)
            {
                if (!create)
                {
                    return null;
                }

                var created = await vault.CreateAsync(name, SecretKind.Generic, _owner, RandomNumberGenerator.GetBytes(32), null, ct).ConfigureAwait(false);

                // Another node may have made it in between: all take the same one.
                existing = (await vault.ListAsync(_owner, ct).ConfigureAwait(false)).Where(m => m.Name == name).MinBy(m => m.Id.Value)
                    ?? throw new InvalidOperationException("The URL signing key could not be created: " + (created.IsSuccess ? "not listed" : created.Error.Code.Value));
            }

            var read = await vault.ReadAsync(existing.Id, _owner, "files-url", ct).ConfigureAwait(false);
            if (!read.IsSuccess)
            {
                throw new InvalidOperationException("The URL signing key could not be read: " + read.Error.Code);
            }

            using var secret = read.Value;
            return _keys[keyId] = secret.Use(bytes => bytes.ToArray());
        }
        finally
        {
            _gate.Release();
        }
    }
}
