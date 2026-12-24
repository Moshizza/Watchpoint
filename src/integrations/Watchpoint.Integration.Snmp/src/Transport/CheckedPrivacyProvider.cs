using System.Buffers.Binary;
using System.Security.Cryptography;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Security;

namespace Watchpoint.Integration.Snmp.Transport;

/// <summary>
/// A privacy provider that checks the lengths of what it decrypted before the library decodes it (C-SNMP §6.2). The library decrypts and
/// decodes <em>before</em> it verifies the digest, and reserves the length an element claims: without this check a sender who knows only a
/// user name, which travels in clear, could make it reserve up to 2 GB.
/// </summary>
internal sealed class CheckedPrivacyProvider : IPrivacyProvider
{
    private readonly IPrivacyProvider _library;
    private readonly PrivProtocol _protocol;
    private readonly byte[] _phrase;

    public CheckedPrivacyProvider(IPrivacyProvider library, PrivProtocol protocol, OctetString phrase)
    {
        _library = library;
        _protocol = protocol;
        _phrase = phrase.GetRaw();
    }

    public OctetString Salt => _library.Salt;

    public IAuthenticationProvider AuthenticationProvider => _library.AuthenticationProvider;

    public ICollection<OctetString>? EngineIds => _library.EngineIds;

    public ISnmpData Encrypt(ISnmpData data, SecurityParameters parameters) => _library.Encrypt(data, parameters);

    public byte[] PasswordToKey(byte[] secret, byte[] engineId) => _library.PasswordToKey(secret, engineId);

    public ISnmpData Decrypt(ISnmpData data, SecurityParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(parameters);

        byte[] plain;
        try
        {
            var encrypted = ((OctetString)data).GetRaw();
            var key = _library.PasswordToKey(_phrase, parameters.EngineId!.GetRaw());
            var salt = parameters.PrivacyParameters!.GetRaw();
#pragma warning disable CS0618 // DES and TripleDES: the protocols of agents in the field.
            plain = _protocol switch
            {
                PrivProtocol.Des => DESPrivacyProvider.Decrypt(encrypted, key, salt),
                _ => DecryptAes(encrypted, key, parameters, salt),
            };
#pragma warning restore CS0618
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException or InvalidCastException or NullReferenceException or OverflowException)
        {
            // The library's parser turns an SnmpException into a message that cannot be read.
            throw new SnmpException("decryption failed", ex);
        }

        // A scoped PDU is a sequence, followed by padding.
        if (!BerGuard.StartsWithWellFormedSequence(plain))
        {
            throw new SnmpException("decryption failed: wrong lengths");
        }

        return DataFactory.CreateSnmpData(plain);
    }

    private byte[] DecryptAes(byte[] encrypted, byte[] key, SecurityParameters parameters, byte[] salt)
    {
        using var aes = Aes.Create();
        aes.Key = key[..(_protocol switch { PrivProtocol.Aes128 => 16, PrivProtocol.Aes192 => 24, _ => 32 })];
        var iv = new byte[16];
        BinaryPrimitives.WriteInt32BigEndian(iv, parameters.EngineBoots!.ToInt32());
        BinaryPrimitives.WriteInt32BigEndian(iv.AsSpan(4), parameters.EngineTime!.ToInt32());
        salt.AsSpan(0, 8).CopyTo(iv.AsSpan(8));

        // CFB is a stream cipher: decrypt whole blocks and cut to the length received.
        var blocks = new byte[(encrypted.Length + 15) / 16 * 16];
        encrypted.CopyTo(blocks, 0);
        return aes.DecryptCfb(blocks, iv, PaddingMode.None, 128)[..encrypted.Length];
    }
}
