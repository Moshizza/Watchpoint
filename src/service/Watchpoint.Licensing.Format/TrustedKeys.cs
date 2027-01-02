namespace Watchpoint.Licensing.Format;

/// <summary>
/// The keys a signature is checked against: <see cref="Embedded"/> in the product. It is internal so that nothing outside
/// the module and its tests can name another set: no setting, environment variable or table holds a key.
/// </summary>
/// <param name="releaseKeys">The release keys.</param>
/// <param name="forLicences">Whether the keys sign licences: only then a developer's build has its own key beside them.</param>
internal sealed class TrustedKeys(IReadOnlyList<EmbeddedKey> releaseKeys, bool forLicences = true)
{
    /// <summary>The keys embedded in this build.</summary>
    public static TrustedKeys Embedded { get; } = new(EmbeddedKeys.ReleaseKeys);

    /// <summary>The keys of the portal's answers embedded in this build.</summary>
    public static TrustedKeys EmbeddedAnswers { get; } = new(EmbeddedKeys.AnswerKeys, forLicences: false);

    /// <summary>Gets whether this build has no key at all, so that no licence can verify.</summary>
    public bool IsEmpty => releaseKeys.Count == 0 && !(forLicences && EmbeddedKeys.AreDevKeysEnabled);

    /// <summary>Finds a trusted key by id; whether it was valid when a document was issued is <see cref="ValidAt"/>.</summary>
    /// <param name="keyId">The key id.</param>
    /// <returns>The key, or <see langword="null"/> when the id is unknown or retired.</returns>
    public EmbeddedKey? Named(string keyId) =>
        EmbeddedKeys.RetiredKeyIds.Contains(keyId, StringComparer.Ordinal)
            ? null
            : (forLicences ? EmbeddedKeys.DevelopmentKey(keyId) : null) ?? releaseKeys.FirstOrDefault(k => string.Equals(k.KeyId, keyId, StringComparison.Ordinal));

    /// <summary>Tells whether <paramref name="key"/> was valid at <paramref name="issuedAt"/>.</summary>
    /// <param name="key">The key.</param>
    /// <param name="issuedAt">The document's <c>issuedAt</c>.</param>
    /// <returns><see langword="true"/> when valid.</returns>
    public static bool ValidAt(EmbeddedKey key, DateTimeOffset issuedAt) =>
        (key.NotBefore is null || issuedAt >= key.NotBefore) && (key.NotAfter is null || issuedAt <= key.NotAfter);

    /// <summary>Finds a trusted key by id, valid at <paramref name="issuedAt"/>.</summary>
    /// <param name="keyId">The key id.</param>
    /// <param name="issuedAt">The document's <c>issuedAt</c>.</param>
    /// <returns>The key, or <see langword="null"/>.</returns>
    public EmbeddedKey? Find(string keyId, DateTimeOffset issuedAt) => Named(keyId) is { } key && ValidAt(key, issuedAt) ? key : null;
}
