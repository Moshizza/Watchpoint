using System.Runtime.InteropServices;
using System.Text;
using Net.Pkcs11Interop.Common;
using Net.Pkcs11Interop.HighLevelAPI;
using Watchpoint.Licensing.Format;

namespace Watchpoint.Portal.Signer;

/// <summary>Where the signing keys are.</summary>
internal interface ISigningKeys : IDisposable
{
    /// <summary>The Ed25519 signature, or <see langword="null"/> when there is no key with this id.</summary>
    byte[]? Sign(string keyId, byte[] data);
}

/// <summary>
/// Keys in an HSM or a hardware token, through PKCS#11. The key never leaves it in plain: a key
/// that could be read out is refused. One that can be copied encrypted into a second token is not, because that is its backup.
/// Each signature has its own session, so a token that was away for a moment works again without a restart.
/// </summary>
internal sealed class Pkcs11Keys : ISigningKeys
{
    private readonly Pkcs11InteropFactories _factories = Factories;
    private readonly Pkcs11Options _options;
    private readonly IPkcs11Library _library;
    private readonly Lock _one = new();

    // Pkcs11Interop asks for libdl.so, which a Linux without compilers does not have; the library itself is libdl.so.2.
    static Pkcs11Keys() => NativeLibrary.SetDllImportResolver(typeof(Pkcs11InteropFactories).Assembly, (name, assembly, path) =>
        name == "libdl" && OperatingSystem.IsLinux() ? NativeLibrary.Load("libdl.so.2", assembly, path) : 0);

    public Pkcs11Keys(Pkcs11Options options)
    {
        _options = options;
        _library = _factories.Pkcs11LibraryFactory.LoadPkcs11Library(_factories, options.Library, AppType.MultiThreaded);
    }

    public static Pkcs11InteropFactories Factories { get; } = new();

    public byte[]? Sign(string keyId, byte[] data)
    {
        lock (_one)
        {
            var slots = _library.GetSlotList(SlotsType.WithTokenPresent).Where(s => s.GetTokenInfo().Label.TrimEnd() == _options.TokenLabel).ToList();
            if (slots is not [var slot])
            {
                throw new InvalidOperationException($"There are {slots.Count} tokens with the label of Signer:Pkcs11:TokenLabel; there must be one.");
            }

            using var session = slot.OpenSession(SessionType.ReadOnly);
            session.Login(CKU.CKU_USER, _options.Pin);
            try
            {
                var keys = session.FindAllObjects([Attribute(CKA.CKA_CLASS, CKO.CKO_PRIVATE_KEY), _factories.ObjectAttributeFactory.Create(CKA.CKA_LABEL, Encoding.UTF8.GetBytes(keyId))]);
                if (keys.Count == 0)
                {
                    return null;
                }

                if (keys.Count > 1 || !session.GetAttributeValue(keys[0], [CKA.CKA_SENSITIVE])[0].GetValueAsBool())
                {
                    throw new InvalidOperationException("The token has this key more than once, or the key can be read out of it in plain.");
                }

                using var mechanism = _factories.MechanismFactory.Create(_options.Mechanism);
                return session.Sign(mechanism, keys[0], data);
            }
            finally
            {
                session.Logout();
            }
        }
    }

    public void Dispose() => _library.Dispose();

    private IObjectAttribute Attribute(CKA type, CKO value) => _factories.ObjectAttributeFactory.Create(type, value);
}

/// <summary>One key from an encrypted file.</summary>
internal sealed class KeyFileKeys(KeyFileOptions options) : ISigningKeys
{
    private readonly (string KeyId, byte[] PrivateKey) _key = KeyFile.Open(File.ReadAllText(options.Path!), options.Passphrases);

    public byte[]? Sign(string keyId, byte[] data) => keyId == _key.KeyId ? Signatures.Sign(data, _key.PrivateKey) : null;

    public void Dispose() => System.Security.Cryptography.CryptographicOperations.ZeroMemory(_key.PrivateKey);
}
