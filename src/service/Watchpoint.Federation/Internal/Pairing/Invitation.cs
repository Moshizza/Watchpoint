using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal.Links;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Federation.Internal.Pairing;

/// <summary>
/// An invitation as an administrator carries it to the other site (spec FED §4): <c>wpfed1.</c> and a base64url JSON document. It holds the whole CA
/// certificate of the inviting site, so the other one never has to believe what it meets on the network.
/// </summary>
internal sealed record Invitation(FederationLinkId Link, FederationRole Role, SiteId Site, string SiteName, IReadOnlyList<string> Addresses, byte[] Ca, byte[] Secret, DateTimeOffset ExpiresAt)
{
    public const int SecretSize = 32;
    public const int MaxName = 200;
    private const string Prefix = "wpfed1.";
    private const int MaxText = 16_384;
    private const int MaxAddresses = 16;
    private const int MaxAddress = 512;

    public static byte[] Hash(byte[] secret) => SHA256.HashData(secret);

    public string Write() => Prefix + Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(
        new Document(Link.Value, Role == FederationRole.Central, Site.Value, SiteName, Addresses, Ca, Secret, ExpiresAt), JsonSerializerOptions.Web));

    public static bool TryRead(string? text, DateTimeOffset now, [NotNullWhen(true)] out Invitation? invitation)
    {
        invitation = null;
        // A mail or a chat may have broken it into lines.
        var compact = string.Concat((text ?? string.Empty).Take(MaxText * 2).Where(c => !char.IsWhiteSpace(c)));
        if (compact.Length > MaxText || !compact.StartsWith(Prefix, StringComparison.Ordinal) || !Base64Url.IsValid(compact.AsSpan(Prefix.Length)))
        {
            return false;
        }

        Document? read;
        try
        {
            read = JsonSerializer.Deserialize<Document>(Base64Url.DecodeFromChars(compact.AsSpan(Prefix.Length)), JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return false;
        }

        if (read is not { Secret.Length: SecretSize, Addresses: { Count: > 0 and <= MaxAddresses } addresses } || read.Link == Guid.Empty || read.Site == Guid.Empty
            || !IsName(read.Name) || !addresses.All(IsAddress) || !LinkTrust.IsAuthority(read.Ca, now))
        {
            return false;
        }

        invitation = new Invitation(FederationLinkId.From(read.Link), read.Central ? FederationRole.Central : FederationRole.Child, SiteId.From(read.Site), read.Name!, addresses,
            read.Ca!, read.Secret, read.Expires.ToUniversalTime());
        return true;
    }

    /// <summary>Whether another site can be reached by it: <c>https://host[:port]</c> and nothing behind it.</summary>
    public static bool IsAddress(string? address) =>
        address is { Length: > 0 and <= MaxAddress } && Uri.TryCreate(address, UriKind.Absolute, out var uri)
        && uri is { Scheme: "https", AbsolutePath: "/", Query: "", Fragment: "", UserInfo: "" } && uri.Host.Length > 0;

    /// <summary>Whether it can be shown as the name of a site or a link.</summary>
    public static bool IsName(string? name) => !string.IsNullOrWhiteSpace(name) && name.Length <= MaxName && !name.Any(char.IsControl);

    /// <summary>Never the secret: an invitation must not get into a log by accident.</summary>
    /// <returns>The id of the link.</returns>
    public override string ToString() => Link.Value.ToString("D");

    /// <summary>The JSON inside; <c>central</c> says whether the invited site becomes the central one.</summary>
    private sealed record Document(Guid Link, bool Central, Guid Site, string? Name, IReadOnlyList<string>? Addresses, byte[]? Ca, byte[]? Secret, DateTimeOffset Expires);
}

/// <summary>What the invited site sends to pair (<c>POST /federation/v1/pair</c> of the inviting one).</summary>
internal sealed record PairRequest(Guid Link, byte[]? Secret, Guid Site, string? Name, byte[]? Ca)
{
    /// <summary>Never the secret.</summary>
    /// <returns>The id of the link.</returns>
    public override string ToString() => Link.ToString("D");
}

/// <summary>The answer: <paramref name="Error"/> is an error code, or <see langword="null"/> when the sites are paired.</summary>
internal sealed record PairAnswer(string? Error, string? Name, int? RetryAfterSeconds);
