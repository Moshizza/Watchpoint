using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Results;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Cluster.Internal.Membership;

/// <summary>The step-up proofs of the changes to the cluster.</summary>
/// <param name="Proofs">The proofs.</param>
internal sealed record ClusterStepUp(SingleUseStepUp Proofs);

/// <summary>
/// Lets a node join (spec CLU §4): makes the tokens, and answers the one request of a node that proves to know one with its certificates and the secrets of
/// the cluster, encrypted for it. What is wrong with a proved request is said and costs nothing; the token is used up just before the answer is made.
/// </summary>
/// <param name="tokens">The tokens.</param>
/// <param name="node">This node.</param>
/// <param name="site">What a new node takes over.</param>
/// <param name="members">The members known here.</param>
/// <param name="servers">How many event log servers the cluster has; <see langword="null"/> when that cannot be found out.</param>
/// <param name="peers">The known nodes.</param>
/// <param name="certificates">The site CA.</param>
/// <param name="secrets">The secrets of the cluster.</param>
/// <param name="audit">The audit.</param>
/// <param name="time">The clock.</param>
/// <param name="logger">The logger.</param>
internal sealed class ClusterJoin(
    JoinService tokens,
    ClusterNodeIdentity node,
    ClusterJoinSettings site,
    Func<IReadOnlyList<NodeInfo>> members,
    Func<CancellationToken, ValueTask<int?>> servers,
    PeerDirectory peers,
    ISiteCertificateService certificates,
    IClusterJoinSecrets secrets,
    IAuditSink audit,
    TimeProvider time,
    ILogger logger)
{
    /// <summary>How many requests an address may send in a minute.</summary>
    public const int RequestsPerMinute = 10;

    /// <summary>The validity of the certificates, as of those a node makes for itself (SEC §7).</summary>
    public static readonly TimeSpan CertificateValidity = TimeSpan.FromDays(730);

    internal const int MaxTrackedAddresses = 10_000;
    private const int MaxNames = 16;
    private const int MaxNameLength = 100;
    private static readonly JsonSerializerOptions _json = JsonSerializerOptions.Web;
    private readonly ConcurrentDictionary<string, Window> _windows = new(StringComparer.Ordinal);
    private long _cleaned;

    /// <summary>Creates a token for an administrator.</summary>
    /// <param name="actor">The administrator.</param>
    /// <param name="withoutWitness">Whether they accept two nodes without a witness.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The token, or why no node could join.</returns>
    public async Task<Result<IssuedJoinToken>> CreateTokenAsync(Guid actor, bool withoutWitness, CancellationToken ct)
    {
        if (CannotServe() is { } error)
        {
            return error;
        }

        if (!(await tokens.CreateAsync(actor, certificates.GetCaFingerprintSha256(), withoutWitness, ct).ConfigureAwait(false)).TryGetValue(out var token, out var failed))
        {
            return failed;
        }

        await audit.WriteAsync(new AuditRecord(new AuditAction("cluster.joinTokenCreated"), AuditOutcome.Success, AuditActor.User(actor, actor.ToString("D")),
            [new AuditObjectRef("cluster.joinToken", token.Id)], null,
            Details(("expiresAt", token.ExpiresAt), ("withoutWitness", withoutWitness)), AuditSeverity.Sensitive), ct).ConfigureAwait(false);
        ClusterLog.JoinTokenCreated(logger, token.Id, token.ExpiresAt, actor);
        return token;
    }

    /// <summary>Answers a request to join.</summary>
    /// <param name="tokenId">The token id.</param>
    /// <param name="payload">The request (<see cref="JoinRequest"/>) as received.</param>
    /// <param name="proof">The proof.</param>
    /// <param name="client">Where it came from.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The encrypted bundle, or the refusal.</returns>
    public async Task<Result<WrappedJoinBundle>> JoinAsync(Guid tokenId, ReadOnlyMemory<byte> payload, ReadOnlyMemory<byte> proof, IPAddress? client, CancellationToken ct)
    {
        var address = ClientOf(client);
        if (!Admit(address, out var retryAfter))
        {
            ClusterLog.JoinRefused(logger, address, ClusterErrors.JoinRateLimitedCode);
            return ClusterErrors.JoinRateLimited((int)Math.Ceiling(retryAfter.TotalSeconds));
        }

        if (!(await tokens.ProveAsync(tokenId, payload, proof, ct).ConfigureAwait(false)).TryGetValue(out var token, out var unknown))
        {
            ClusterLog.JoinRefused(logger, address, unknown.Code.Value);
            return unknown;
        }

        using var held = token;

        // From here the request is of somebody an administrator gave the token to: they are told what is wrong, and can try again.
        var answer = await AnswerAsync(token, payload, address, ct).ConfigureAwait(false);
        if (!answer.IsSuccess)
        {
            ClusterLog.JoinRefused(logger, address, answer.Error.Code.Value);
            await audit.WriteAsync(new AuditRecord(new AuditAction("cluster.nodeJoined"), AuditOutcome.Failure, AuditActor.System("cluster-join"),
                [new AuditObjectRef("cluster.joinToken", tokenId)], null, Details(("address", address), ("error", answer.Error.Code.Value)), AuditSeverity.Sensitive), ct)
                .ConfigureAwait(false);
        }

        return answer;
    }

    private async Task<Result<WrappedJoinBundle>> AnswerAsync(ProvedJoinToken token, ReadOnlyMemory<byte> payload, string address, CancellationToken ct)
    {
        JoinRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<JoinRequest>(payload.Span, _json);
        }
        catch (JsonException)
        {
            request = null;
        }

        if (request is null || Invalid(request) is not null)
        {
            return CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt(request is null ? string.Empty : Invalid(request)!, "join request")]);
        }

        using var recipient = JoinCrypto.ReadPublicKey(request.PublicKey);
        if (recipient is null)
        {
            return CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt("/publicKey", "ECDH P-256 public key")]);
        }

        if (!VersionCompatibility.WorkTogether(request.Version, node.Version))
        {
            return ClusterErrors.VersionIncompatible(node.Version, request.Version!);
        }

        if (members().FirstOrDefault(m => m.State != NodeState.Left && (m.Id.Value == request.NodeId || string.Equals(m.Name, request.Name, StringComparison.OrdinalIgnoreCase))) is { } same)
        {
            return ClusterErrors.NodeExists(same.Name);
        }

        if (CannotServe() is { } cannot)
        {
            return cannot;
        }

        // With two nodes the second takes over the work, but only the first has the event log: when it is away, both stop (CLU §4.5).
        if (!token.Record.WithoutWitness && !request.WithoutWitness)
        {
            if (await servers(ct).ConfigureAwait(false) is not { } count)
            {
                return ClusterErrors.NoQuorum();
            }

            // The second node's server has no part of the log and does not count there, but the third that comes makes three.
            if (Math.Max(count, peers.Peers.Count) < 2)
            {
                return ClusterErrors.NoWitness();
            }
        }

        var names = request.DnsNames ?? [];
        var addresses = (request.IpAddresses ?? []).Select(IPAddress.Parse).ToList();
        var subject = request.NodeId.ToString("D");
        if (!(await certificates.IssueFromCsrAsync(request.ServerCsr ?? string.Empty,
            new CertificateRequestSpec(request.Name!, names, addresses, CertificateUsage.Server, CertificateValidity), ct).ConfigureAwait(false)).TryGetValue(out var server, out var refused))
        {
            return refused;
        }

        using var serverCertificate = server;
        if (!(await certificates.IssueFromCsrAsync(request.NodeCsr ?? string.Empty,
            new CertificateRequestSpec(subject, names, addresses, CertificateUsage.ServerAndClient, CertificateValidity), ct).ConfigureAwait(false)).TryGetValue(out var own, out refused))
        {
            return refused;
        }

        using var nodeCertificate = own;
        if (!secrets.Export(site.BootstrapSecrets).TryGetValue(out var shared, out refused))
        {
            return refused;
        }

        using var exported = shared;
        var used = await tokens.UseAsync(token, ct).ConfigureAwait(false);
        if (!used.IsSuccess)
        {
            return used.Error;
        }

        // The others let it in from here on.
        var peer = new ClusterPeer(request.NodeId, request.Name!, KeyOf(nodeCertificate), subject);
        var added = await peers.AddAsync(peer, ct).ConfigureAwait(false);
        if (!added.IsSuccess)
        {
            return added.Error;
        }

        // Recorded before it is handed out: nobody gets the secrets without a trace.
        await audit.WriteAsync(new AuditRecord(new AuditAction("cluster.nodeJoined"), AuditOutcome.Success, AuditActor.System("cluster-join"),
            [new AuditObjectRef("cluster.node", request.NodeId), new AuditObjectRef("cluster.joinToken", token.Record.Id)], null,
            Details(("name", request.Name), ("address", address), ("tokenBy", token.Record.CreatedBy), ("thumbprint", nodeCertificate.GetCertHashString(HashAlgorithmName.SHA256))),
            AuditSeverity.Critical), CancellationToken.None).ConfigureAwait(false);
        ClusterLog.JoinAnswered(logger, request.NodeId, request.Name!, address);

        var copy = exported.Use(s => s.ToArray());
        var plain = JsonSerializer.SerializeToUtf8Bytes(
            new JoinBundle(node.SiteId, site.Settings, site.Routes, certificates.GetCaCertificate().ExportCertificatePem(), serverCertificate.ExportCertificatePem(),
                nodeCertificate.ExportCertificatePem(), [.. peers.Peers.Where(p => p.Id != peer.Id), peer], copy),
            _json);
        try
        {
            return token.Key.Use(k => JoinCrypto.Wrap(plain, recipient, k, token.Record.Id, payload.Span));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            CryptographicOperations.ZeroMemory(copy);
        }
    }

    /// <summary>What the event log servers compare: the SHA-256 of the public key.</summary>
    /// <param name="certificate">A node certificate.</param>
    /// <returns>Lower-case hex.</returns>
    internal static string KeyOf(System.Security.Cryptography.X509Certificates.X509Certificate2 certificate) =>
        Convert.ToHexStringLower(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));

    /// <summary>One subscriber, one count: with IPv6 that is a /64, not an address.</summary>
    internal static string ClientOf(IPAddress? client)
    {
        if (client is null)
        {
            return "unknown";
        }

        if (client.IsIPv4MappedToIPv6)
        {
            return client.MapToIPv4().ToString();
        }

        if (client.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return client.ToString();
        }

        var bytes = client.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    private Error? CannotServe() => site.LocalDatabase is { } database ? ClusterErrors.DatabaseLocal(database)
        : !peers.CanLetIn ? ClusterErrors.LogAlone()
        : members().FirstOrDefault(m => m.State != NodeState.Left && m.StandbyUntil < time.GetUtcNow()) is { } unlicensed ? ClusterErrors.NotLicensed(unlicensed.Name)
        : null;

    /// <summary>The JSON pointer of the first field that cannot be used, or <see langword="null"/>.</summary>
    private static string? Invalid(JoinRequest r) =>
        r.NodeId == Guid.Empty ? "/nodeId"
        : string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > MaxNameLength || r.Name.Any(char.IsControl) ? "/name"
        : r.Version is null or { Length: > MaxNameLength } ? "/version"
        : r.Roles is not { Count: > 0 } || r.Roles.Any(x => !Enum.TryParse<NodeRole>(x, ignoreCase: true, out var role) || !Enum.IsDefined(role)) ? "/roles"
        : r.DnsNames is { Count: > MaxNames } || r.DnsNames?.Any(d => d is null || d.Length > 253 || Uri.CheckHostName(d) != UriHostNameType.Dns) == true ? "/dnsNames"
        : r.IpAddresses is { Count: > MaxNames } || r.IpAddresses?.Any(i => !IPAddress.TryParse(i, out _)) == true ? "/ipAddresses"
        : null;

    private static JsonElement Details(params (string Name, object? Value)[] values) =>
        JsonSerializer.SerializeToElement(values.ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal));

    /// <summary>A fixed one-minute window per client address.</summary>
    private bool Admit(string address, out TimeSpan retryAfter)
    {
        var now = time.GetUtcNow();
        if (_windows.Count >= MaxTrackedAddresses && !_windows.ContainsKey(address))
        {
            // Full. It is looked through once a minute at most; until there is room, the addresses that are new share one count.
            var last = Interlocked.Read(ref _cleaned);
            if (now.UtcTicks - last < TimeSpan.TicksPerMinute || Interlocked.CompareExchange(ref _cleaned, now.UtcTicks, last) != last)
            {
                return Count("others", now, out retryAfter);
            }

            foreach (var stale in _windows.Where(w => now - w.Value.Start >= TimeSpan.FromMinutes(1)).Select(w => w.Key).ToList())
            {
                _windows.TryRemove(stale, out _);
            }
        }

        return Count(_windows.Count >= MaxTrackedAddresses ? "others" : address, now, out retryAfter);
    }

    private bool Count(string address, DateTimeOffset now, out TimeSpan retryAfter)
    {
        var window = _windows.GetOrAdd(address, _ => new Window(now));
        lock (window)
        {
            if (now - window.Start >= TimeSpan.FromMinutes(1))
            {
                window.Start = now;
                window.Count = 0;
            }

            retryAfter = window.Start + TimeSpan.FromMinutes(1) - now;
            return ++window.Count <= RequestsPerMinute;
        }
    }

    private sealed class Window(DateTimeOffset start)
    {
        public DateTimeOffset Start { get; set; } = start;

        public int Count { get; set; }
    }
}
