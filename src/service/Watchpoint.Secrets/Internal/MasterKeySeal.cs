using System.Text;
using Watchpoint.Kernel.Results;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Secrets.Internal;

/// <summary>Values under the master key outside the vault: key id (8 ASCII characters), nonce, ciphertext and tag.</summary>
internal static class MasterKeySeal
{
    private const int KeyIdLength = 8;

    public static byte[] Seal(MasterKeyAccessor keys, byte[] aad, ReadOnlySpan<byte> value)
    {
        var key = keys.Ring.Current;
        var (nonce, ciphertext) = EnvelopeCipher.SealWithMasterKey(value, aad, key);
        return [.. Encoding.ASCII.GetBytes(key.KeyId), .. nonce, .. ciphertext];
    }

    public static Result<SecretValue> Open(MasterKeyAccessor keys, byte[] aad, ReadOnlySpan<byte> sealedValue, string what)
    {
        const int Head = KeyIdLength + EnvelopeCipher.NonceSize;
        if (sealedValue.Length > Head
            && keys.Ring.Find(Encoding.ASCII.GetString(sealedValue[..KeyIdLength])) is { } key
            && EnvelopeCipher.OpenWithMasterKey(sealedValue[KeyIdLength..Head].ToArray(), sealedValue[Head..].ToArray(), aad, key) is { } value)
        {
            return value;
        }

        return SecretsErrors.IntegrityFailed(what);
    }
}

/// <summary>The messages between nodes (spec SEC §6.5).</summary>
internal sealed class NodeSeal(MasterKeyAccessor keys) : INodeSeal
{
    public byte[] Seal(string name, ReadOnlySpan<byte> message) => MasterKeySeal.Seal(keys, Aad(name), message);

    public Result<SecretValue> Open(string name, ReadOnlySpan<byte> sealedMessage) => MasterKeySeal.Open(keys, Aad(name), sealedMessage, "node-message");

    private static byte[] Aad(string name) => Encoding.UTF8.GetBytes("wp-node|" + name);
}
