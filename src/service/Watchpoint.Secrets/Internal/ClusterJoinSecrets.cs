using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Watchpoint.Kernel.Results;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Secrets.Internal;

/// <summary>The secrets side of a cluster join (spec SEC §6.4). The sealed form is key id (8 ASCII characters), nonce, ciphertext and tag.</summary>
internal sealed class ClusterJoinSecrets(MasterKeyAccessor keys, IBootstrapSecretStore bootstrap) : IClusterJoinSecrets
{
    private const int KeyIdLength = 8;

    /// <summary>Each node has these for itself: the keys of its certificates and the token of its own event log server.</summary>
    private static readonly string[] _own = [SiteCertificateService.NodeKeyName, SiteCertificateService.LinkKeyName, "nats.token"];

    public byte[] Seal(string name, ReadOnlySpan<byte> value)
    {
        var key = keys.Ring.Current;
        var (nonce, ciphertext) = EnvelopeCipher.SealWithMasterKey(value, Aad(name), key);
        return [.. Encoding.ASCII.GetBytes(key.KeyId), .. nonce, .. ciphertext];
    }

    public Result<SecretValue> Open(string name, ReadOnlySpan<byte> sealedValue)
    {
        const int Head = KeyIdLength + EnvelopeCipher.NonceSize;
        if (sealedValue.Length > Head
            && keys.Ring.Find(Encoding.ASCII.GetString(sealedValue[..KeyIdLength])) is { } key
            && EnvelopeCipher.OpenWithMasterKey(sealedValue[KeyIdLength..Head].ToArray(), sealedValue[Head..].ToArray(), Aad(name), key) is { } value)
        {
            return value;
        }

        return SecretsErrors.IntegrityFailed("cluster-join");
    }

    public Result<SecretValue> Export(IReadOnlyCollection<string> bootstrapNames)
    {
        ArgumentNullException.ThrowIfNull(bootstrapNames);
        var values = new Dictionary<string, SecretValue>(StringComparer.Ordinal);
        try
        {
            foreach (var name in bootstrapNames.Prepend(SiteCertificateService.CaKeyName).Except(_own, StringComparer.Ordinal).Where(bootstrap.Exists))
            {
                if (!bootstrap.Read(name).TryGetValue(out var value, out var error))
                {
                    return error;
                }

                values.Add(name, value);
            }

            // One pinned buffer, large enough from the start: growing would leave copies behind.
            var size = 256 + Base64.GetMaxEncodedToUtf8Length(EnvelopeCipher.KeySize) + values.Sum(v => (6 * v.Key.Length) + 16 + Base64.GetMaxEncodedToUtf8Length(v.Value.Length));
            var buffer = SecretValue.AllocatePinned(size);
            try
            {
                using var stream = new MemoryStream(buffer);
                using (var json = new Utf8JsonWriter(stream))
                {
                    json.WriteStartObject();
                    json.WriteBase64String("masterKey", keys.Ring.Current.Bytes);
                    json.WriteStartObject("bootstrap");
                    foreach (var (name, value) in values)
                    {
                        value.Use(v =>
                        {
                            json.WriteBase64String(name, v);
                            return true;
                        });
                    }

                    json.WriteEndObject();
                    json.WriteEndObject();
                }

                return SecretValue.Copy(buffer.AsSpan(0, (int)stream.Position));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(buffer);
            }
        }
        finally
        {
            foreach (var value in values.Values)
            {
                value.Dispose();
            }
        }
    }

    private static byte[] Aad(string name) => Encoding.UTF8.GetBytes("wp-cluster-join|" + name);
}
