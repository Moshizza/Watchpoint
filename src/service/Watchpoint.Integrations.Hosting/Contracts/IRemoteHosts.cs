using System.Security.Cryptography.X509Certificates;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Integrations.Hosting.Contracts;

/// <summary>
/// What the remote host link trusts (IHO §8, §14), provided by the host registry: the site CA, the paired hosts' certificates
/// and the revocation list. Every lookup is answered from memory: it runs in each TLS handshake.
/// </summary>
public interface IRemoteHostTrust
{
    /// <summary>Gets the site CA: remote hosts' client certificates must chain to it, and the link's server certificate is issued by it.</summary>
    X509Certificate2 CertificateAuthority { get; }

    /// <summary>Issues the server certificate of the host link listener (site CA, server usage only).</summary>
    /// <param name="dnsNames">The names the node is reached by.</param>
    /// <param name="validity">How long it is valid.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The certificate, with its private key.</returns>
    Task<X509Certificate2> IssueServerCertificateAsync(IReadOnlyList<string> dnsNames, TimeSpan validity, CancellationToken ct);

    /// <summary>The paired remote host with this id; <see langword="null"/> when it is unknown, deleted or not a remote host.</summary>
    /// <param name="hostId">The host id (the certificate's common name).</param>
    /// <returns>Its credential, or <see langword="null"/>.</returns>
    RemoteHostCredential? Find(Guid hostId);

    /// <summary>Whether a certificate was revoked (its host was deleted).</summary>
    /// <param name="thumbprint">The certificate's SHA-256 thumbprint (uppercase hexadecimal).</param>
    /// <returns><see langword="true"/> when it must be refused.</returns>
    bool IsRevoked(string thumbprint);

    /// <summary>
    /// A host opened a session with this certificate. When it is the host's current certificate, the previous one (kept during a
    /// renewal) is forgotten and stops being accepted.
    /// </summary>
    /// <param name="hostId">The host id.</param>
    /// <param name="thumbprint">The certificate's SHA-256 thumbprint.</param>
    void OnAuthenticated(Guid hostId, string thumbprint);

    /// <summary>
    /// Renews a host's certificate (IHO §8 step 5): issues one for the CSR's public key with the host id as common name, makes it
    /// the host's current certificate and keeps the old one as previous.
    /// </summary>
    /// <param name="hostId">The authenticated host.</param>
    /// <param name="csrPem">The PKCS#10 request (PEM) signed by the host's new key.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The new certificate (PEM), or why it was refused.</returns>
    Task<Result<string>> RenewAsync(Guid hostId, string csrPem, CancellationToken ct);

    /// <summary>Gets the site's package signing keys, sent to remote hosts (they add them to the keys built into the host, IHO §9).</summary>
    IReadOnlyList<Loading.Packages.PackageKey> SitePackageKeys { get; }

    /// <summary>Gets whether packages signed with a development key may run (on remote hosts too).</summary>
    bool AllowDevelopmentPackages { get; }
}

/// <summary>A paired remote host as the link authenticator sees it.</summary>
/// <param name="HostId">The host id.</param>
/// <param name="Enabled">Whether it may connect.</param>
/// <param name="Thumbprint">Its current certificate's SHA-256 thumbprint.</param>
/// <param name="PreviousThumbprint">Its previous certificate's thumbprint, accepted until it connects with the current one.</param>
public sealed record RemoteHostCredential(Guid HostId, bool Enabled, string? Thumbprint, string? PreviousThumbprint);

/// <summary>
/// Remote integration hosts (IHO §8–§10): hosts on other machines that connect to this node over mTLS. IRT asks for a
/// connector when a connection's host mode is <c>Remote</c>; the proxy forwards every call over the host's session.
/// </summary>
public interface IRemoteHosts
{
    /// <summary>Creates the proxy of a new connector instance on a remote host. Its initialization fails while the host is not connected.</summary>
    /// <param name="hostId">The remote host.</param>
    /// <param name="spec">What the host needs to load and run the connector (<see cref="IsolatedConnectorSpec.PackageSha256"/> set).</param>
    /// <returns>The connector proxy.</returns>
    IConnector CreateConnector(Guid hostId, IsolatedConnectorSpec spec);

    /// <summary>Gets the remote hosts this node has seen or runs connectors on.</summary>
    IReadOnlyList<RemoteHostSnapshot> Hosts { get; }

    /// <summary>The remote host with this id, if this node has seen it.</summary>
    /// <param name="hostId">The host id.</param>
    /// <returns>Its snapshot, or <see langword="null"/>.</returns>
    RemoteHostSnapshot? Find(Guid hostId);

    /// <summary>
    /// Ends a host's session at once (it was disabled or deleted): the host is told to stop its connections, and its new
    /// handshakes are refused by <see cref="IRemoteHostTrust"/>.
    /// </summary>
    /// <param name="hostId">The host id.</param>
    /// <param name="reason">Why (<c>disabled</c>, <c>revoked</c>).</param>
    void Disconnect(Guid hostId, string reason);
}

/// <summary>A remote host at one moment.</summary>
/// <param name="Id">Its id.</param>
/// <param name="State"><see cref="HostState.Ready"/> while its link is up, <see cref="HostState.Unavailable"/> otherwise.</param>
/// <param name="Connections">The connections whose instances this node runs on it.</param>
public sealed record RemoteHostSnapshot(Guid Id, HostState State, IReadOnlyList<Guid> Connections)
{
    /// <summary>Gets the host program's version it reported.</summary>
    public string? Version { get; init; }

    /// <summary>Gets the OS the host reported.</summary>
    public string? Os { get; init; }

    /// <summary>Gets the process architecture the host reported.</summary>
    public string? Arch { get; init; }

    /// <summary>Gets the address its link comes from.</summary>
    public string? Address { get; init; }

    /// <summary>Gets the last resource status the host sent.</summary>
    public IsolatedHostStatus? Status { get; init; }

    /// <summary>Gets when the host last sent its status.</summary>
    public DateTimeOffset? LastSeen { get; init; }

    /// <summary>Gets since when it is unavailable (its link dropped, or it never connected since the node started).</summary>
    public DateTimeOffset? UnavailableSince { get; init; }

    /// <summary>Gets the buffered observations the host dropped (its buffer was full), as it last reported.</summary>
    public long BufferDropped { get; init; }
}

/// <summary>
/// The listener remote hosts connect to (IHO §8, §14): it listens only once a remote host is paired (at node start when the
/// registry has one, else when the first one pairs), so a node without remote hosts opens no port for them. Nothing listens
/// when <see cref="HostingOptions.RemoteUrls"/> is empty.
/// </summary>
public interface IRemoteHostListener
{
    /// <summary>Starts listening (once; later calls do nothing). A listener that cannot bind (address in use) is logged and left off.</summary>
    /// <param name="ct">Cancels the start.</param>
    /// <returns>A task completing once it listens (or gave up).</returns>
    Task StartAsync(CancellationToken ct);

    /// <summary>Stops listening; the remote hosts' sessions end (they reconnect to another node, or to this one later).</summary>
    /// <param name="ct">Cancels the stop.</param>
    /// <returns>A task completing once stopped.</returns>
    Task StopAsync(CancellationToken ct);
}
