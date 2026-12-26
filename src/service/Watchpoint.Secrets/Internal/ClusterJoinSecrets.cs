using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Watchpoint.Kernel.Results;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Secrets.Internal;

/// <summary>The secrets side of a cluster join (spec SEC §6.4).</summary>
internal sealed class ClusterJoinSecrets(MasterKeyAccessor keys, IBootstrapSecretStore bootstrap) : IClusterJoinSecrets
{
    /// <summary>Each node has these for itself: the keys of its certificates and the token of its own event log server.</summary>
    private static readonly string[] _own = [SiteCertificateService.NodeKeyName, SiteCertificateService.LinkKeyName, "nats.token"];

    public byte[] Seal(string name, ReadOnlySpan<byte> value) => MasterKeySeal.Seal(keys, Aad(name), value);

    public Result<SecretValue> Open(string name, ReadOnlySpan<byte> sealedValue) => MasterKeySeal.Open(keys, Aad(name), sealedValue, "cluster-join");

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
