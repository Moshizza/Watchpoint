using System.Collections.Concurrent;
using System.Security.Cryptography;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Hosting.Internal.Protocol;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Kernel.Results;
using Model = Watchpoint.Integration.Abstractions.Model;

namespace Watchpoint.Integrations.Hosting.Internal.Isolated;

/// <summary>The address hosts connect to (resolved by the host link server).</summary>
/// <param name="Address">A Unix domain socket path or a pipe name.</param>
internal sealed record HostLinkEndpoint(string Address)
{
    /// <summary>The default endpoint of this node process.</summary>
    public static HostLinkEndpoint Default(HostingOptions options) => new(options.Endpoint.Length > 0
        ? options.Endpoint
        : OperatingSystem.IsWindows() ? $"watchpoint-hostlink-{Environment.ProcessId}-{Suffix()}" : Path.Combine(Path.GetTempPath(), $"wp-hostlink-{Environment.ProcessId}-{Suffix()}.sock"));

    private static string Suffix() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
}

/// <summary>
/// The isolated hosts of the node (IHO §6): one supervised host per group key (<see cref="IsolatedHost"/>), started on first use,
/// and the sessions they open.
/// </summary>
internal sealed class IsolatedHostManager(HostingOptions options, IHostLauncher launcher, HostLinkEndpoint endpoint, TimeProvider time, ILoggerFactory loggers,
    IEnumerable<IHostObserver>? observers = null)
    : IIsolatedHosts, IIsolatedHostDirectory, IAsyncDisposable
{
    private readonly Lock _disabledLock = new();
    private readonly HashSet<Guid> _disabled = [];
    private readonly ConcurrentDictionary<string, IsolatedHost> _byKey = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IsolatedHost> _byId = new(StringComparer.Ordinal);
    private readonly ILogger _logger = loggers.CreateLogger("Watchpoint.Integrations.Hosting");
    private readonly IHostObserver[] _observers = [.. observers ?? []];
    private HostEnvironment? _environment;

    public IReadOnlyCollection<IsolatedHost> Hosts => [.. _byKey.Values];

    IReadOnlyList<IsolatedHostSnapshot> IIsolatedHostDirectory.Hosts => [.. _byKey.Values.Select(h => h.Snapshot())];

    public IsolatedHostSnapshot? Find(Guid hostId) => _byId.GetValueOrDefault(hostId.ToString("D"))?.Snapshot();

    public bool Restart(Guid hostId) => _byId.GetValueOrDefault(hostId.ToString("D"))?.Restart() ?? false;

    public void SetEnabled(Guid hostId, bool enabled)
    {
        lock (_disabledLock)
        {
            if (enabled)
            {
                _disabled.Remove(hostId);
            }
            else
            {
                _disabled.Add(hostId);
            }
        }

        _byId.GetValueOrDefault(hostId.ToString("D"))?.SetEnabled(enabled);
    }

    private HostEnvironment Environment => _environment ??= new HostEnvironment(options, launcher, endpoint, time, _logger, _observers);

    public IConnector CreateConnector(IsolatedConnectorSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var host = Host(IsolationGroups.KeyOf(spec));
        host.Require(spec);
        return new RemoteConnector(spec, host, options, time, _logger);
    }

    public Task<NodeHostSession> GetSessionAsync(string key, CancellationToken ct) => Host(key).GetSessionAsync(ct);

    /// <summary>The host of a group key (created stopped on first use).</summary>
    /// <remarks>
    /// Under a lock, not <c>GetOrAdd</c>: its factory can run twice for one key, and the host found by id (the one a session is
    /// accepted for) would then not be the one that is launched, so that every session of the launched one is refused.
    /// </remarks>
    public IsolatedHost Host(string key)
    {
        if (_byKey.TryGetValue(key, out var existing))
        {
            return existing;
        }

        // The lock of the disabled hosts: a host is created with the setting that applies to it.
        lock (_disabledLock)
        {
            if (_byKey.TryGetValue(key, out existing))
            {
                return existing;
            }

            var host = new IsolatedHost(key, Environment);
            if (_disabled.Contains(host.HostId))
            {
                host.StartDisabled();
            }

            // By id first: a host that can be found by its key, and so launched, is already known to AcceptAsync.
            _byId[host.Id] = host;
            _byKey[key] = host;
            return host;
        }
    }

    /// <summary>Accepts (or refuses) a host's session: known host id, its one-time token, a shared protocol version.</summary>
    public async Task AcceptAsync(Hello hello, IAsyncStreamReader<HostToNode> reader, IServerStreamWriter<NodeToHost> writer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(hello);
        if (hello.ResumeToken.Length > 0)
        {
            await ResumeAsync(hello, reader, writer, ct).ConfigureAwait(false);
            return;
        }

        if (!_byId.TryGetValue(hello.HostId, out var host) || !host.TakeToken(hello.SessionToken))
        {
            HostingLog.SessionRefused(_logger, hello.HostId, HostingErrors.SessionRefused);
            await NodeHostSession.RefuseAsync(writer, Error.Forbidden(HostingErrors.SessionRefused, ("host", hello.HostId))).ConfigureAwait(false);
            return;
        }

        if (NodeHostSession.Negotiate(hello) is not { } protocol)
        {
            HostingLog.SessionRefused(_logger, hello.HostId, HostingErrors.ProtocolVersionUnsupported);
            var refusal = Error.Unprocessable(HostingErrors.ProtocolVersionUnsupported, ("min", (long)NodeHostSession.MinProtocol), ("max", (long)NodeHostSession.MaxProtocol));
            await NodeHostSession.RefuseAsync(writer, refusal).ConfigureAwait(false);
            host.Fail(new HostLinkException(HostingErrors.ProtocolVersionUnsupported, Model.FailureCategory.IncompatibleVersion, "The host speaks no protocol version of the node."));
            return;
        }

        host.Describe(hello.HostVersion, hello.Os, hello.Arch);
        var session = new NodeHostSession(host.Id, options, time, _logger);
        var running = session.RunAsync(protocol, reader, writer, ct);
        host.OnSessionOpened(session, hello.ProcessId);
        HostingLog.HostReady(_logger, host.Id, hello.Kind.ToString(), hello.HostVersion, hello.ProcessId);
        await running.ConfigureAwait(false);
    }

    private async Task ResumeAsync(Hello hello, IAsyncStreamReader<HostToNode> reader, IServerStreamWriter<NodeToHost> writer, CancellationToken ct)
    {
        if (!_byId.TryGetValue(hello.HostId, out var host) || NodeHostSession.Negotiate(hello) is not { } protocol || host.Resume(hello, protocol, reader, writer, ct) is not { } running)
        {
            HostingLog.SessionRefused(_logger, hello.HostId, HostingErrors.SessionRefused);
            await NodeHostSession.RefuseAsync(writer, Error.Forbidden(HostingErrors.SessionRefused, ("host", hello.HostId))).ConfigureAwait(false);
            return;
        }

        await running.ConfigureAwait(false);
    }

    /// <summary>Asks every host to stop its connections, then kills those still running 10 s after the grace period. None restarts.</summary>
    public async Task ShutdownAsync(CancellationToken ct) =>
        await Task.WhenAll(_byKey.Values.Select(h => h.ShutdownAsync(options.ShutdownGrace, ct))).ConfigureAwait(false);

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(options.ShutdownGrace + TimeSpan.FromSeconds(10));
        await ShutdownAsync(timeout.Token).ConfigureAwait(false);
    }
}
