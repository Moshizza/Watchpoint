namespace Watchpoint.PushRelay.Tokens;

internal enum PushPlatform
{
    Apns,
    Fcm,
}

/// <summary>A phone of a site: the relay token that the site has, and the token that Apple or Google knows.</summary>
internal sealed class PhoneToken
{
    /// <summary>The hash of the relay token. The token itself is only at the site.</summary>
    public required byte[] Id { get; init; }

    public Guid SiteId { get; init; }

    public PushPlatform Platform { get; init; }

    public required string App { get; init; }

    /// <summary>The language of texts that the relay writes: en, fr or ar.</summary>
    public required string Language { get; init; }

    /// <summary>Finds the same phone of the same site again.</summary>
    public required byte[] Lookup { get; init; }

    /// <summary>The token of Apple or Google, encrypted.</summary>
    public required byte[] Encrypted { get; init; }

    /// <summary>The key (<see cref="RelayKeys.Id"/>) with which <see cref="Encrypted"/> can be read.</summary>
    public required byte[] KeyId { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>When it was registered or last renewed.</summary>
    public DateTimeOffset UsedAt { get; set; }
}
