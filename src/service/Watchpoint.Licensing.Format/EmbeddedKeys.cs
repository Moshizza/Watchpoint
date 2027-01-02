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
/// plus, only in a build compiled with <c>WATCHPOINT_DEV_KEYS</c>, a key reserved for development/testing.
/// </summary>
public static class EmbeddedKeys
{
    /// <summary>The key id of the development/test key, trusted only when <see cref="AreDevKeysEnabled"/>.</summary>
    public const string DevKeyId = "lic-dev-test";

    /// <summary>
    /// The release keys embedded in the product: the public halves of keys the company makes and keeps outside this
    /// repository (spec LIC §4). Empty until such a key exists; no licence verifies then.
    /// </summary>
    public static IReadOnlyList<EmbeddedKey> ReleaseKeys { get; } = [];

    /// <summary>
    /// The keys with which the portal signs its answers to check-ins (spec LIC §9). Never one of <see cref="ReleaseKeys"/>: who can answer a
    /// check-in must not be able to make a licence. Empty until such a key exists; no check-in succeeds then.
    /// </summary>
    public static IReadOnlyList<EmbeddedKey> AnswerKeys { get; } = [];

    /// <summary>Key ids that are refused whatever set of keys is trusted, and are never used again.</summary>
    public static IReadOnlyList<string> RetiredKeyIds { get; } = ["lic-2026-1"];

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

    /// <summary>The development key, when this build trusts it and <paramref name="keyId"/> names it.</summary>
    internal static EmbeddedKey? DevelopmentKey(string keyId) =>
        AreDevKeysEnabled && string.Equals(keyId, DevKeyId, StringComparison.Ordinal) ? _devKey : null;
}
