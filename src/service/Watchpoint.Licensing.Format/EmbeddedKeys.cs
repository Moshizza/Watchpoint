using System.Reflection;

namespace Watchpoint.Licensing.Format;

/// <summary>A public key a licence or request document signature may be verified against (spec LIC §4).</summary>
/// <param name="KeyId">The key id named by <c>signature.keyId</c>.</param>
/// <param name="PublicKey">The raw Ed25519 public key (32 bytes).</param>
/// <param name="NotBefore">Start of validity, compared against the document's <c>issuedAt</c>.</param>
/// <param name="NotAfter">End of validity, compared against the document's <c>issuedAt</c>.</param>
/// <param name="IsDevelopmentOnly">Whether this key is trusted only when <see cref="EmbeddedKeys.AreDevKeysEnabled"/>.</param>
public sealed record EmbeddedKey(string KeyId, byte[] PublicKey, DateTimeOffset? NotBefore, DateTimeOffset? NotAfter, bool IsDevelopmentOnly = false);

/// <summary>
/// The Ed25519 public keys the node and the portal trust (spec LIC §4): the release keys embedded in the product,
/// plus, only in a build compiled with <c>WATCHPOINT_DEV_KEYS</c>, a key reserved for development/testing. Never
/// trust a key id this class does not return: unknown key id is <c>licensing.licence.unknown_key</c>.
/// </summary>
public static class EmbeddedKeys
{
    /// <summary>The key id of the development/test key, trusted only when <see cref="AreDevKeysEnabled"/>.</summary>
    public const string DevKeyId = "lic-dev-test";

    /// <summary>
    /// The release keys embedded in the product. In a real release these are the licensing team's signing keys;
    /// the key below is a fixture key for this repository (the company's portal and real keys are out of scope,
    /// spec LIC §1).
    /// </summary>
    public static IReadOnlyList<EmbeddedKey> ReleaseKeys { get; } =
    [
        new EmbeddedKey(
            "lic-2026-1",
            Convert.FromBase64String("ufdedeXs50H7zJp6DjNtd+hPdSBggAy+SkWaC+O7NMk="),
            NotBefore: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            NotAfter: null),
    ];

    private static readonly EmbeddedKey _devKey = new(
        DevKeyId,
        Convert.FromBase64String("jOMCokedhOqrC4HgOmqXPcCpeCzYdu6/rsPrHV9Hk7s="),
        NotBefore: null,
        NotAfter: null,
        IsDevelopmentOnly: true);

    /// <summary>
    /// Gets whether this assembly was compiled with <c>WATCHPOINT_DEV_KEYS</c> (spec LIC §4): release builds must
    /// not define the constant, so this is <see langword="false"/> there (LIC-U-003 checks the assembly attribute).
    /// </summary>
    public static bool AreDevKeysEnabled { get; } =
        typeof(EmbeddedKeys).Assembly.GetCustomAttribute<DevKeysEnabledAttribute>() is not null;

    /// <summary>
    /// Finds a trusted key by id, valid at <paramref name="issuedAt"/>. Returns <see langword="null"/> for an
    /// unknown key id, a release key outside its validity period, or the development key when
    /// <see cref="AreDevKeysEnabled"/> is <see langword="false"/>.
    /// </summary>
    /// <param name="keyId">The key id.</param>
    /// <param name="issuedAt">The document's <c>issuedAt</c> timestamp.</param>
    /// <returns>The key, or <see langword="null"/> when not trusted.</returns>
    public static EmbeddedKey? Find(string keyId, DateTimeOffset issuedAt)
    {
        ArgumentNullException.ThrowIfNull(keyId);
        if (AreDevKeysEnabled && string.Equals(keyId, DevKeyId, StringComparison.Ordinal))
        {
            return _devKey;
        }

        var release = ReleaseKeys.FirstOrDefault(k => string.Equals(k.KeyId, keyId, StringComparison.Ordinal));
        if (release is null)
        {
            return null;
        }

        return (release.NotBefore is null || issuedAt >= release.NotBefore)
               && (release.NotAfter is null || issuedAt <= release.NotAfter)
            ? release
            : null;
    }
}
