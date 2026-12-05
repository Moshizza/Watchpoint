using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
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
/// The isolated hosts of the node (IHO §6): one host per group key, started on first use, and the session each opens. A host
/// whose process or session is gone is started again on next use (supervision with delays and crash loops: T4.01b).
/// </summary>
internal sealed class IsolatedHostManager(HostingOptions options, IHostLauncher launcher, HostLinkEndpoint endpoint, TimeProvider time, ILoggerFactory loggers)
    : IIsolatedHosts, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, IsolatedHost> _byKey = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IsolatedHost> _byId = new(StringComparer.Ordinal);
    private readonly ILogger _logger = loggers.CreateLogger("Watchpoint.Integrations.Hosting");

    public IReadOnlyCollection<IsolatedHost> Hosts => [.. _byKey.Values];

    public IConnector CreateConnector(IsolatedConnectorSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var key = IsolationGroups.KeyOf(spec);
        return new RemoteConnector(spec, ct => GetSessionAsync(key, ct), time, _logger);
    }

    public Task<NodeHostSession> GetSessionAsync(string key, CancellationToken ct) =>
        _byKey.GetOrAdd(key, k =>
        {
            var host = new IsolatedHost(k, this);
            _byId[host.Id] = host;
            return host;
        }).GetSessionAsync(ct);

    /// <summary>Accepts (or refuses) a host's session: known host id, its one-time token, a shared protocol version.</summary>
    public async Task AcceptAsync(Hello hello, IAsyncStreamReader<HostToNode> reader, IServerStreamWriter<NodeToHost> writer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(hello);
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

        var session = new NodeHostSession(host.Id, options, time, _logger);
        var running = session.RunAsync(protocol, reader, writer, ct);
        host.Attach(session);
        HostingLog.HostReady(_logger, host.Id, hello.Kind.ToString(), hello.HostVersion, hello.ProcessId);
        await running.ConfigureAwait(false);
    }

    /// <summary>Asks every host to stop its connections, then kills those still running after the grace period.</summary>
    public async Task ShutdownAsync(CancellationToken ct) =>
        await Task.WhenAll(_byKey.Values.Select(h => h.ShutdownAsync(options.ShutdownGrace, ct))).ConfigureAwait(false);

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(options.ShutdownGrace + TimeSpan.FromSeconds(10));
        await ShutdownAsync(timeout.Token).ConfigureAwait(false);
    }

    /// <summary>One host process and its session.</summary>
    internal sealed class IsolatedHost(string key, IsolatedHostManager owner)
    {
        private readonly Lock _lock = new();
        private TaskCompletionSource<NodeHostSession>? _ready;
        private NodeHostSession? _session;
        private IHostProcess? _process;
        private byte[]? _token;

        public string Key { get; } = key;

        public string Id { get; } = Guid.CreateVersion7().ToString("D");

        public NodeHostSession? Session => _session;

        public IHostProcess? Process => _process;

        public async Task<NodeHostSession> GetSessionAsync(CancellationToken ct)
        {
            Task<NodeHostSession> ready;
            lock (_lock)
            {
                if (_session is { HasEnded: false } session)
                {
                    return session;
                }

                if (_ready is null || _ready.Task.IsCompleted)
                {
                    Start();
                }

                ready = _ready!.Task;
            }

            return await ready.WaitAsync(ct).ConfigureAwait(false);
        }

        /// <summary>Checks the one-time token (constant time) and forgets it.</summary>
        public bool TakeToken(string token)
        {
            lock (_lock)
            {
                if (_token is not { } expected)
                {
                    return false;
                }

                var ok = CryptographicOperations.FixedTimeEquals(expected, Encoding.UTF8.GetBytes(token));
                if (ok)
                {
                    _token = null;
                }

                return ok;
            }
        }

        public void Attach(NodeHostSession session)
        {
            lock (_lock)
            {
                _session = session;
            }

            _ready?.TrySetResult(session);
        }

        public void Fail(Exception error) => _ready?.TrySetException(error);

        public async Task ShutdownAsync(TimeSpan grace, CancellationToken ct)
        {
            var (session, process) = (_session, _process);
            if (process is null)
            {
                return;
            }

            session?.Shutdown("node stopping", grace);
            try
            {
                await process.Exited.WaitAsync(grace + TimeSpan.FromSeconds(10), owner.Time, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                process.Kill();
            }
        }

        private void Start()
        {
            var tokenText = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            _token = Encoding.UTF8.GetBytes(tokenText);
            _session = null;
            var ready = _ready = new TaskCompletionSource<NodeHostSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_process is { } previous)
            {
                previous.Kill();
                previous.Dispose();
            }

            HostingLog.HostStarting(owner._logger, Id, Key);
            IHostProcess process;
            try
            {
                process = _process = owner.Launcher.Launch(Id, owner.Endpoint.Address, tokenText);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            {
                ready.TrySetException(new HostLinkException(HostingErrors.HostStartFailed, Model.FailureCategory.InternalError, $"Host {Id} could not start: {ex.Message}"));
                return;
            }

            _ = WatchExitAsync(process, ready);
            _ = WatchReadyAsync(process, ready);
        }

        private async Task WatchExitAsync(IHostProcess process, TaskCompletionSource<NodeHostSession> ready)
        {
            var code = await process.Exited.ConfigureAwait(false);
            HostingLog.HostExited(owner._logger, Id, code, string.Join(" | ", process.StderrTail.TakeLast(3)), "next use");
            ready.TrySetException(new HostLinkException(HostingErrors.HostStartFailed, Model.FailureCategory.InternalError, $"Host {Id} exited with code {code} before its session opened."));
        }

        private async Task WatchReadyAsync(IHostProcess process, TaskCompletionSource<NodeHostSession> ready)
        {
            try
            {
                await ready.Task.WaitAsync(owner.Options.ReadyTimeout, owner.Time).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                if (ready.TrySetException(new HostLinkException(HostingErrors.HostStartFailed, Model.FailureCategory.Timeout, $"Host {Id} did not open its session within {owner.Options.ReadyTimeout}.")))
                {
                    process.Kill();
                }
            }
            catch (HostLinkException)
            {
                // Failed otherwise (exit, refusal): already reported.
            }
        }
    }

    private HostingOptions Options => options;

    private IHostLauncher Launcher => launcher;

    private HostLinkEndpoint Endpoint => endpoint;

    private TimeProvider Time => time;
}
