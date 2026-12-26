using System.Security.Cryptography;
using System.Text;
using Watchpoint.Kernel.Results;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Secrets.Internal;

/// <summary>
/// The messages between nodes (spec SEC §6.5): the id of the master key (8 ASCII characters), nonce, ciphertext and tag, under a key of its own that is
/// derived from the master key. So this purpose never uses the master key itself.
/// </summary>
internal sealed class NodeSeal(MasterKeyAccessor keys) : INodeSeal
{
    private const int KeyIdLength = 8;
    private const int Head = KeyIdLength + EnvelopeCipher.NonceSize;

    public byte[] Seal(string name, ReadOnlySpan<byte> message)
    {
        var master = keys.Ring.Current;
        using var key = Derive(master);
        var (nonce, ciphertext) = EnvelopeCipher.SealWithMasterKey(message, Encoding.UTF8.GetBytes(name), key);
        return [.. Encoding.ASCII.GetBytes(master.KeyId), .. nonce, .. ciphertext];
    }

    public Result<SecretValue> Open(string name, ReadOnlySpan<byte> sealedMessage)
    {
        if (sealedMessage.Length > Head && keys.Ring.Find(Encoding.ASCII.GetString(sealedMessage[..KeyIdLength])) is { } master)
        {
            using var key = Derive(master);
            if (EnvelopeCipher.OpenWithMasterKey(sealedMessage[KeyIdLength..Head].ToArray(), sealedMessage[Head..].ToArray(), Encoding.UTF8.GetBytes(name), key) is { } message)
            {
                return message;
            }
        }

        return SecretsErrors.IntegrityFailed("node-message");
    }

    private static MasterKey Derive(MasterKey master)
    {
        Span<byte> key = stackalloc byte[MasterKey.Size];
        try
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA256, master.Bytes, key, [], "watchpoint node messages v1"u8);
            return new MasterKey(key);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
