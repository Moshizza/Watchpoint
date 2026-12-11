using System.Collections.Concurrent;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Hosting.Internal.Protocol;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Integrations.Hosting.Internal.Remote;

/// <summary>
/// The remote hosts of this node (IHO §8–§10): one <see cref="RemoteHost"/> per host id, created when a connection is placed on
/// it or when it connects; the authenticated sessions; and the packages the node serves them (<c>FetchPackage</c>).
/// </summary>
internal sealed class RemoteHostManager : IRemoteHosts, IAsyncDisposable
{
    private readonly ConcurrentDictionary<Guid, RemoteHost> _hosts = new();
    private readonly ConcurrentDictionary<string, string> _packages = new(StringComparer.Ordinal);
    private readonly HostingOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly RemoteHostEnvironment _environment;

    public RemoteHostManager(HostingOptions options, IRemoteHostTrust trust, TimeProvider time, ILoggerFactory loggers, IEnumerable<IHostObserver>? observers = null)
    {
        ArgumentNullException.ThrowIfNull(loggers);
        _options = options;
        _time = time;
        _logger = loggers.CreateLogger("Watchpoint.Integrations.Hosting");
        _environment = new RemoteHostEnvironment(options, trust, time, _logger, [.. observers ?? []]);
        Authenticator = new RemoteHostAuthenticator(trust, time);
    }

    /// <summary>Gets the authenticator of client certificates (used in each handshake and again for each call).</summary>
    public RemoteHostAuthenticator Authenticator { get; }

    /// <summary>Gets the trust (the registry).</summary>
    public IRemoteHostTrust Trust => _environment.Trust;

    public IReadOnlyList<RemoteHostSnapshot> Hosts => [.. _hosts.Values.Select(h => h.Snapshot())];

    public RemoteHostSnapshot? Find(Guid hostId) => _hosts.GetValueOrDefault(hostId)?.Snapshot();

    public void Disconnect(Guid hostId, string reason) => _hosts.GetValueOrDefault(hostId)?.Disconnect(reason);

    public IConnector CreateConnector(Guid hostId, IsolatedConnectorSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (spec.PackageSha256.Length > 0)
        {
            _packages[PackageKey(spec.PackageId, spec.PackageVersion, spec.PackageSha256)] = spec.PackageDir;
        }

        return new RemoteConnector(spec, Host(hostId), _options, _time, _logger);
    }

    /// <summary>The remote host with this id (created unavailable on first use).</summary>
    public RemoteHost Host(Guid hostId) => _hosts.GetOrAdd(hostId, id => new RemoteHost(id, _environment));

    /// <summary>
    /// The verified copy of a package a connection on a remote host uses, by its manifest hash: what <c>FetchPackage</c> serves.
    /// Nothing else is served.
    /// </summary>
    public string? PackageDir(string packageId, string version, string sha256) =>
        _packages.GetValueOrDefault(PackageKey(packageId, version, sha256.ToLowerInvariant())) is { } dir && Directory.Exists(dir) ? dir : null;

    /// <summary>
    /// Runs the session of an authenticated host (its certificate named <paramref name="authenticated"/>): the Hello must name the
    /// same host, as a remote host, and share a protocol version.
    /// </summary>
    public async Task AcceptAsync(RemoteAuthentication authenticated, string address, Hello hello, IAsyncStreamReader<HostToNode> reader, IServerStreamWriter<NodeToHost> writer,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(authenticated);
        ArgumentNullException.ThrowIfNull(hello);
        if (authenticated.HostId is not { } hostId || !Guid.TryParse(hello.HostId, out var claimed) || claimed != hostId || hello.Kind != HostKind.Remote)
        {
            // A host cannot speak for another: the id comes from its certificate.
            HostingLog.SessionRefused(_logger, hello.HostId, HostingErrors.SessionRefused);
            await NodeHostSession.RefuseAsync(writer, Error.Forbidden(HostingErrors.SessionRefused, ("host", hello.HostId))).ConfigureAwait(false);
            return;
        }

        if (NodeHostSession.Negotiate(hello) is not { } protocol)
        {
            HostingLog.SessionRefused(_logger, hello.HostId, HostingErrors.ProtocolVersionUnsupported);
            var refusal = Error.Unprocessable(HostingErrors.ProtocolVersionUnsupported, ("min", (long)NodeHostSession.MinProtocol), ("max", (long)NodeHostSession.MaxProtocol));
            await NodeHostSession.RefuseAsync(writer, refusal).ConfigureAwait(false);
            return;
        }

        Trust.OnAuthenticated(hostId, authenticated.Thumbprint!);
        await Host(hostId).Accept(hello, protocol, address, reader, writer, ct).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        foreach (var host in _hosts.Values)
        {
            host.Close();
        }

        return ValueTask.CompletedTask;
    }

    private static string PackageKey(string id, string version, string sha256) => $"{id}@{version}#{sha256}";
}
