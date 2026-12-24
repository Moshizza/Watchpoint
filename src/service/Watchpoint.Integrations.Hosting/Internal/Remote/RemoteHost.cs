using Grpc.Core;
using Microsoft.Extensions.Logging;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Hosting.Internal.Protocol;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Kernel.Protobuf;
using Model = Watchpoint.Integration.Abstractions.Model;

namespace Watchpoint.Integrations.Hosting.Internal.Remote;

/// <summary>What a remote host needs from the node: settings (its resume window), trust, clock, logs and observers.</summary>
internal sealed record RemoteHostEnvironment(HostingOptions Options, IRemoteHostTrust Trust, TimeProvider Time, ILogger Logger, IReadOnlyList<IHostObserver> Observers)
{
    /// <summary>Gets the settings of remote host sessions: the remote resume window (IHO §5.4, <see cref="HostingOptions.RemoteResumeWindow"/>).</summary>
    public HostingOptions SessionOptions { get; } = Options with { ResumeWindow = Options.RemoteResumeWindow };
}

/// <summary>
/// A remote host as this node sees it (IHO §9–§10): it connects by itself, so the node only keeps its session. Ready while its
/// link is up; Unavailable otherwise. A dropped link waits to be resumed for <see cref="HostingOptions.RemoteResumeWindow"/>
/// (the host keeps running its connectors and buffers what they observe); a new link that cannot resume opens a new session
/// and the instances are initialized again. After <see cref="HostingOptions.FailoverDelay"/> unavailable, the instances whose
/// connection has a backup host are relaunched (IRT then picks the backup), and the host is told to dispose of them once it is
/// back, so a connection never runs on both.
/// </summary>
internal sealed class RemoteHost(Guid hostId, RemoteHostEnvironment env) : IConnectorHost
{
    /// <summary>The group key remote hosts report to <see cref="IHostObserver"/>.</summary>
    public const string GroupKey = "remote";

    private readonly Lock _lock = new();
    private readonly HashSet<RemoteConnector> _instances = [];
    private readonly HashSet<string> _orphans = new(StringComparer.Ordinal);
    private NodeHostSession? _session;
    private HostState _state = HostState.Unavailable;
    private DateTimeOffset _unavailableSince = env.Time.GetUtcNow();
    private (string Version, string Os, string Arch)? _software;
    private string? _address;
    private DateTimeOffset? _lastSeen;
    private long _bufferDropped;
    private ITimer? _failover;
    private ITimer? _resumeExpiry;
    private int _generation;

    public Guid HostId { get; } = hostId;

    public string Id => HostId.ToString("D");

    public HostState State
    {
        get
        {
            lock (_lock)
            {
                return _state;
            }
        }
    }

    /// <summary>Gets the open session (tests).</summary>
    public NodeHostSession? Session => _session;

    /// <summary>Gets the instance ids the host must dispose of once it is back (tests).</summary>
    public IReadOnlyCollection<string> Orphans
    {
        get
        {
            lock (_lock)
            {
                return [.. _orphans];
            }
        }
    }

    private TimeProvider Time => env.Time;

    /// <summary>The host's session; the host must be connected (a remote host is not started by the node).</summary>
    public Task<NodeHostSession> GetSessionAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            return _state == HostState.Ready && _session is { HasEnded: false, IsAttached: true } session
                ? Task.FromResult(session)
                : Task.FromException<NodeHostSession>(Unavailable());
        }
    }

    public void Attach(RemoteConnector instance)
    {
        lock (_lock)
        {
            _instances.Add(instance);
        }
    }

    public void Detach(RemoteConnector instance)
    {
        lock (_lock)
        {
            if (_instances.Remove(instance) && _state != HostState.Ready)
            {
                // Its Dispose could not reach the host: the host disposes of it once it is back.
                _orphans.Add(instance.InstanceId);
            }
        }
    }

    /// <summary>An instance stopped answering: a remote host cannot be killed, so its session is renewed (it stops and re-initializes its instances).</summary>
    public Task<bool> AbandonAsync(RemoteConnector instance, NodeHostSession? session)
    {
        ArgumentNullException.ThrowIfNull(instance);
        Detach(instance);
        if (session is not null)
        {
            HostingLog.OldInstanceMayRun(env.Logger, instance.Spec.ConnectionId, Id);
        }

        return Task.FromResult(session is null);
    }

    public void ReportHung(string reason)
    {
        NodeHostSession? session;
        lock (_lock)
        {
            if (_state != HostState.Ready || _session is null)
            {
                return;
            }

            HostingLog.HostHung(env.Logger, Id, reason);
            Record("hung", reason);
            session = _session;
            _session = null;
            Lose("hung");
        }

        // Closing it refuses its resume: the host opens a new session, stopping what it ran.
        session.Close();
    }

    /// <summary>
    /// The host authenticated and said Hello on a new link: its session is resumed when the token matches one waiting for it,
    /// otherwise a new session opens (a link still open from the same host is closed: the newest wins).
    /// </summary>
    public Task Accept(Hello hello, uint protocol, string address, IAsyncStreamReader<HostToNode> reader, IServerStreamWriter<NodeToHost> writer, CancellationToken ct)
    {
        Task running;
        NodeHostSession? replaced = null;
        NodeHostSession session;
        RemoteConnector[] instances;
        string[] orphans;
        bool resumed;
        lock (_lock)
        {
            _software = (hello.HostVersion, hello.Os, hello.Arch);
            _address = address;
            if (hello.ResumeToken.Length > 0 && _session is { HasEnded: false, IsAttached: false } waiting && waiting.Matches(hello.ResumeToken)
                && waiting.TryResume(hello.LastNodeSeq, reader, writer, ct) is { } resuming)
            {
                session = waiting;
                running = resuming;
                resumed = true;
            }
            else
            {
                replaced = _session;
                session = Open();
                running = session.RunAsync(protocol, reader, writer, ct);
                resumed = false;
            }

            _session = session;
            _generation++;
            _state = HostState.Ready;
            _lastSeen = Time.GetUtcNow(); // seen now: its first status only comes after the status interval
            CancelTimers();
            instances = [.. _instances];
            orphans = [.. _orphans];
            _orphans.Clear();
            Record(resumed ? "resumed" : "ready", $"from {address}, version {hello.HostVersion}");
        }

        replaced?.Close();
        HostingLog.RemoteSession(env.Logger, Id, resumed ? "resumed" : "opened", address);
        if (resumed)
        {
            foreach (var orphan in orphans)
            {
                _ = DisposeOrphanAsync(session, orphan);
            }

            foreach (var instance in instances)
            {
                instance.OnHostReachable();
            }
        }
        else
        {
            // A new session: the host stopped whatever it ran; the instances still here start again in it.
            foreach (var instance in instances)
            {
                instance.OnHostRestarted(session);
            }
        }

        return running;
    }

    /// <summary>Ends the session at once: the host is told to stop its connections (disabled, deleted).</summary>
    public void Disconnect(string reason)
    {
        NodeHostSession? session;
        lock (_lock)
        {
            session = _session;
            _session = null;
            if (_state == HostState.Ready)
            {
                Lose(reason);
            }

            Record("disconnected", reason);
        }

        if (session is not null)
        {
            // The host ends the link once its connections stopped; past the grace the node ends it.
            session.Shutdown(reason, ShutdownGrace);
            _ = CloseLaterAsync(session);
        }
    }

    /// <summary>How long a host told to shut down has to stop its connections.</summary>
    public static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(10);

    private async Task CloseLaterAsync(NodeHostSession session)
    {
        try
        {
            await session.Ended.WaitAsync(ShutdownGrace + TimeSpan.FromSeconds(5), Time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            session.Close();
        }
    }

    /// <summary>The host at this moment.</summary>
    public RemoteHostSnapshot Snapshot()
    {
        lock (_lock)
        {
            var status = _state == HostState.Ready && _session?.LastStatus is { } last
                ? new IsolatedHostStatus(last.CpuPercent, last.WorkingSetBytes, last.ManagedBytes, (int)last.Threads, (long)last.BufferedObservations)
                : null;
            return new RemoteHostSnapshot(HostId, _state, [.. _instances.Select(i => i.Spec.ConnectionId).Distinct()])
            {
                Version = _software?.Version,
                Os = _software?.Os,
                Arch = _software?.Arch,
                Address = _address,
                Status = status,
                LastSeen = _lastSeen,
                UnavailableSince = _state == HostState.Ready ? null : _unavailableSince,
                BufferDropped = _bufferDropped,
            };
        }
    }

    /// <summary>The node is stopping: the session ends (the host keeps running and reconnects to another node or later).</summary>
    public void Close()
    {
        NodeHostSession? session;
        lock (_lock)
        {
            session = _session;
            _session = null;
            CancelTimers();
        }

        session?.Close();
    }

    private NodeHostSession Open()
    {
        var session = new NodeHostSession(Id, env.SessionOptions, Time, env.Logger);
        session.Detached = OnDetached;
        session.StatusReceived = () => OnStatus(session);
        session.Welcoming = Welcome;
        session.RenewCertificate = RenewAsync;
        _ = WatchAsync(session);
        return session;
    }

    private void Welcome(Welcome welcome)
    {
        welcome.AllowDevelopmentPackages = env.Trust.AllowDevelopmentPackages;
        foreach (var key in env.Trust.SitePackageKeys)
        {
            welcome.PackageKeys.Add(new SitePackageKey
            {
                KeyId = key.KeyId,
                PublicKey = Google.Protobuf.ByteString.CopyFrom(key.PublicKey),
                Development = key.Development,
                NotBeforeUs = key.NotBefore is { } from ? WpValueProto.ToMicroseconds(from) : 0,
                NotAfterUs = key.NotAfter is { } until ? WpValueProto.ToMicroseconds(until) : 0,
            });
        }
    }

    private async Task<CertificateIssued> RenewAsync(string csrPem, CancellationToken ct)
    {
        var result = await env.Trust.RenewAsync(HostId, csrPem, ct).ConfigureAwait(false);
        Record(result.IsSuccess ? "certificateRenewed" : "certificateRenewalRefused", result.IsSuccess ? string.Empty : result.Error.Code.Value, locked: false);
        return result.TryGetValue(out var pem, out var error)
            ? new CertificateIssued { CertificatePem = pem }
            : new CertificateIssued { Refusal = error.ToProto() };
    }

    private void OnStatus(NodeHostSession session)
    {
        long dropped = 0;
        lock (_lock)
        {
            if (!ReferenceEquals(session, _session))
            {
                return;
            }

            _lastSeen = Time.GetUtcNow();
            // The host reports the drops since its previous status (it resets its count once reported): a delta, summed here.
            if (session.LastStatus is { BufferDropped: > 0 } status)
            {
                dropped = (long)Math.Min(status.BufferDropped, long.MaxValue / 2);
                _bufferDropped += dropped;
            }
        }

        if (dropped > 0)
        {
            HostingLog.RemoteBufferDropped(env.Logger, Id, dropped);
            Record("bufferDropped", dropped.ToString(System.Globalization.CultureInfo.InvariantCulture), locked: false);
        }

        foreach (var observer in env.Observers)
        {
            try
            {
                observer.OnHostStatus(Id);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                HostingLog.ObserverFailed(env.Logger, Id, ex);
            }
        }
    }

    /// <summary>The link dropped; the session waits to be resumed. The node cannot reach the instances meanwhile.</summary>
    private void OnDetached(NodeHostSession session)
    {
        RemoteConnector[] instances;
        lock (_lock)
        {
            if (!ReferenceEquals(session, _session) || _state != HostState.Ready)
            {
                return;
            }

            HostingLog.RemoteLinkLost(env.Logger, Id);
            Lose("linkLost");
            instances = [.. _instances];
            var generation = _generation;
            _resumeExpiry = Time.CreateTimer(_ => ExpireResume(session, generation), null, env.Options.RemoteResumeWindow, Timeout.InfiniteTimeSpan);
        }

        foreach (var instance in instances)
        {
            instance.OnHostUnreachable();
        }
    }

    /// <summary>The session ended (closed, or its link lost with no resume window).</summary>
    private async Task WatchAsync(NodeHostSession session)
    {
        await session.Ended.ConfigureAwait(false);
        lock (_lock)
        {
            if (ReferenceEquals(session, _session))
            {
                _session = null;
                if (_state == HostState.Ready)
                {
                    Lose("linkLost");
                }
            }
        }
    }

    private void ExpireResume(NodeHostSession session, int generation)
    {
        lock (_lock)
        {
            if (generation != _generation || !ReferenceEquals(session, _session) || session.IsAttached)
            {
                return;
            }

            _session = null;
            Record("sessionExpired", $"not resumed within {env.Options.RemoteResumeWindow}");
        }

        session.Close();
    }

    /// <summary>The host became unavailable (locked): the failover timer starts.</summary>
    private void Lose(string reason)
    {
        _state = HostState.Unavailable;
        _unavailableSince = Time.GetUtcNow();
        Record("unavailable", reason);
        var generation = _generation;
        _failover?.Dispose();
        _failover = Time.CreateTimer(_ => Failover(generation), null, env.Options.FailoverDelay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Unavailable for <see cref="HostingOptions.FailoverDelay"/>: the connections that have a backup host start again (IRT
    /// places them on it). No automatic move back (IHO §9).
    /// </summary>
    private void Failover(int generation)
    {
        RemoteConnector[] moving;
        lock (_lock)
        {
            if (generation != _generation || _state == HostState.Ready)
            {
                return;
            }

            moving = [.. _instances.Where(i => i.Spec.BackupHostId is { } backup && backup != HostId)];
        }

        foreach (var instance in moving)
        {
            instance.OnHostFaulted(HostingErrors.HostUnavailable, relaunch: true);
        }
    }

    private static async Task DisposeOrphanAsync(NodeHostSession session, string instanceId)
    {
        try
        {
            await session.RequestAsync(new Request { InstanceId = instanceId, Dispose = new Empty() }, RequestTimeouts.Dispose, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (HostLinkException)
        {
            // The host is gone again: the next new session stops everything anyway.
        }
    }

    private void CancelTimers()
    {
        _failover?.Dispose();
        _failover = null;
        _resumeExpiry?.Dispose();
        _resumeExpiry = null;
    }

    private HostLinkException Unavailable() =>
        new(HostingErrors.HostUnavailable, Model.FailureCategory.ConnectionDown, $"Remote host {Id} is not connected.");

    private void Record(string kind, string detail, bool locked = true)
    {
        HostState state;
        if (locked)
        {
            state = _state;
        }
        else
        {
            lock (_lock)
            {
                state = _state;
            }
        }

        var timelineEvent = new HostTimelineEvent(Time.GetUtcNow(), kind, detail);
        foreach (var observer in env.Observers)
        {
            try
            {
                observer.OnHostEvent(Id, GroupKey, state, timelineEvent);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                HostingLog.ObserverFailed(env.Logger, Id, ex);
            }
        }
    }
}
