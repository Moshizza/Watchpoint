namespace Watchpoint.Licensing.Format;

/// <summary>
/// The keys a signature is checked against: <see cref="Embedded"/> in the product. It is internal so that nothing outside
/// the module and its tests can name another set: no setting, environment variable or table holds a key.
/// </summary>
/// <param name="releaseKeys">The release keys.</param>
internal sealed class TrustedKeys(IReadOnlyList<EmbeddedKey> releaseKeys)
{
    /// <summary>The keys embedded in this build.</summary>
    public static TrustedKeys Embedded { get; } = new(EmbeddedKeys.ReleaseKeys);

    /// <summary>Gets whether this build has no key at all, so that no licence can verify.</summary>
    public bool IsEmpty => releaseKeys.Count == 0 && !EmbeddedKeys.AreDevKeysEnabled;

    /// <summary>Finds a trusted key by id, valid at <paramref name="issuedAt"/>.</summary>
    /// <param name="keyId">The key id.</param>
    /// <param name="issuedAt">The document's <c>issuedAt</c>.</param>
    /// <returns>The key, or <see langword="null"/> when the id is unknown, retired, or not valid then.</returns>
    public EmbeddedKey? Find(string keyId, DateTimeOffset issuedAt)
    {
        if (EmbeddedKeys.RetiredKeyIds.Contains(keyId, StringComparer.Ordinal))
        {
            return null;
        }

        if (EmbeddedKeys.DevelopmentKey(keyId) is { } development)
        {
            return development;
        }

        var key = releaseKeys.FirstOrDefault(k => string.Equals(k.KeyId, keyId, StringComparison.Ordinal));
        return key is not null && (key.NotBefore is null || issuedAt >= key.NotBefore) && (key.NotAfter is null || issuedAt <= key.NotAfter)
            ? key
            : null;
    }
}
