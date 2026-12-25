using System.Security.Cryptography;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Cluster.Contracts;

/// <summary>What the host tells the cluster module about this site, for the nodes that join it (spec CLU §4).</summary>
/// <param name="Settings">The settings a new node takes over (<c>Database:…</c>), by key; never a password.</param>
/// <param name="BootstrapSecrets">The bootstrap secrets these settings name.</param>
/// <param name="Routes">The event log servers a new node connects to (<c>nats-route://host:port</c>).</param>
/// <param name="LocalDatabase">The key of a database that only this machine reaches (<c>localhost</c>), or <see langword="null"/>.</param>
public sealed record ClusterJoinSettings(
    IReadOnlyDictionary<string, string> Settings, IReadOnlyList<string> BootstrapSecrets, IReadOnlyList<string> Routes, string? LocalDatabase);

/// <summary>
/// A join token as an administrator carries it to the new node: <c>&lt;id&gt;.&lt;secret&gt;.&lt;SHA-256 of the site CA&gt;</c>. The new node never sends it: it proves
/// that it knows it (<see cref="JoinCrypto"/>), and finds the right cluster by the last part.
/// </summary>
public sealed class JoinToken
{
    private const int SecretSize = 32;
    private readonly byte[] _key;

    private JoinToken(Guid id, byte[] key, string caFingerprint)
    {
        Id = id;
        _key = key;
        CaFingerprint = caFingerprint;
    }

    /// <summary>Gets the id; not a secret.</summary>
    public Guid Id { get; }

    /// <summary>Gets the SHA-256 of the site CA certificate (upper-case hex): the new node talks to no other.</summary>
    public string CaFingerprint { get; }

    /// <summary>Gets the key that proves the token: the SHA-256 of its secret.</summary>
    internal ReadOnlySpan<byte> Key => _key;

    /// <summary>Reads a token.</summary>
    /// <param name="text">The token; space around it is ignored.</param>
    /// <returns>The token, or <c>cluster.join.token_invalid</c>.</returns>
    public static Result<JoinToken> Parse(string? text)
    {
        var parts = (text ?? string.Empty).Trim().Split('.');
        if (parts.Length != 3 || !Guid.TryParseExact(parts[0], "N", out var id) || parts[2].Length != 64 || !parts[2].All(char.IsAsciiHexDigit))
        {
            return ClusterErrors.JoinTokenInvalid();
        }

        var secret = new byte[SecretSize];
        try
        {
            return System.Buffers.Text.Base64Url.IsValid(parts[1], out var length) && length == SecretSize
                && System.Buffers.Text.Base64Url.DecodeFromChars(parts[1], secret) == SecretSize
                ? new JoinToken(id, SHA256.HashData(secret), parts[2].ToUpperInvariant())
                : ClusterErrors.JoinTokenInvalid();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    /// <summary>Makes a new token.</summary>
    /// <param name="id">Its id.</param>
    /// <param name="caFingerprint">The SHA-256 of the site CA.</param>
    /// <returns>The token as text, shown once, and as a key.</returns>
    internal static (string Text, JoinToken Token) Create(Guid id, string caFingerprint)
    {
        var secret = RandomNumberGenerator.GetBytes(SecretSize);
        var text = id.ToString("N") + "." + System.Buffers.Text.Base64Url.EncodeToString(secret) + "." + caFingerprint;
        var token = new JoinToken(id, SHA256.HashData(secret), caFingerprint);
        CryptographicOperations.ZeroMemory(secret);
        return (text, token);
    }

    /// <summary>Never the secret: a token must not get into a log by accident.</summary>
    /// <returns>The id.</returns>
    public override string ToString() => Id.ToString("D");
}

/// <summary>What a node sends to join (the payload of <c>POST /api/v1/cluster/join</c>).</summary>
/// <param name="NodeId">Its node id.</param>
/// <param name="Name">Its name.</param>
/// <param name="Version">Its product version.</param>
/// <param name="Roles">Its roles.</param>
/// <param name="DnsNames">The names it is reached by, for its server certificate.</param>
/// <param name="IpAddresses">The addresses it is reached by.</param>
/// <param name="ServerCsr">The request for its server certificate (PEM, ECDSA P-256).</param>
/// <param name="NodeCsr">The request for its node certificate, for the connections between nodes; another key.</param>
/// <param name="PublicKey">Its fresh ECDH P-256 key (SubjectPublicKeyInfo): the answer is encrypted for it.</param>
/// <param name="WithoutWitness">Whether whoever joins it accepts two nodes without a witness.</param>
public sealed record JoinRequest(
    Guid NodeId, string? Name, string? Version, IReadOnlyList<string>? Roles, IReadOnlyList<string>? DnsNames, IReadOnlyList<string>? IpAddresses,
    string? ServerCsr, string? NodeCsr, byte[]? PublicKey, bool WithoutWitness = false);

/// <summary>What a joined node gets, encrypted.</summary>
/// <param name="SiteId">The site.</param>
/// <param name="Settings">The settings it takes over.</param>
/// <param name="Routes">The event log servers it connects to.</param>
/// <param name="CaCertificate">The site CA (PEM).</param>
/// <param name="ServerCertificate">Its server certificate (PEM).</param>
/// <param name="NodeCertificate">Its node certificate (PEM).</param>
/// <param name="Peers">The known nodes, itself included: its event log server lets in these only.</param>
/// <param name="Secrets">The secrets of the cluster (<c>IClusterJoinSecrets.Export</c>).</param>
public sealed record JoinBundle(
    Guid SiteId, IReadOnlyDictionary<string, string> Settings, IReadOnlyList<string> Routes, string CaCertificate, string ServerCertificate, string NodeCertificate,
    IReadOnlyList<ClusterPeer> Peers, byte[] Secrets);

/// <summary>An encrypted <see cref="JoinBundle"/>.</summary>
/// <param name="EphemeralPublicKey">The answering node's ephemeral ECDH P-256 key (SubjectPublicKeyInfo).</param>
/// <param name="Nonce">The AES-GCM nonce.</param>
/// <param name="Ciphertext">The encrypted bundle.</param>
/// <param name="Tag">The AES-GCM tag.</param>
public sealed record WrappedJoinBundle(byte[] EphemeralPublicKey, byte[] Nonce, byte[] Ciphertext, byte[] Tag);
