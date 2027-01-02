using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Integrations.Contracts;

/// <summary>The kind of an integration host (IHO §1).</summary>
public enum HostKind
{
    /// <summary>A process of this node (IHO §6).</summary>
    Isolated,

    /// <summary>A host on another machine, paired with the site (IHO §8, T4.02).</summary>
    Remote,
}

/// <summary>The resources of a running host: what it last reported, and its limits.</summary>
/// <param name="CpuPercent">CPU use, percent of one core.</param>
/// <param name="WorkingSetBytes">Working set.</param>
/// <param name="ManagedBytes">Managed heap.</param>
/// <param name="Threads">Threads.</param>
/// <param name="BufferedObservations">Observations waiting for the node's acknowledgement.</param>
/// <param name="MemoryLimitMb">The memory limit it runs with.</param>
/// <param name="Limiter">The resource limiter applying the limits (<c>jobObject</c>, <c>cgroup</c>, <c>managedHeap</c>…).</param>
public sealed record HostResourceStatus(double CpuPercent, long WorkingSetBytes, long ManagedBytes, int Threads, long BufferedObservations, int MemoryLimitMb,
    string Limiter);

/// <summary>An integration host as the registry shows it (IHO §7).</summary>
/// <param name="Id">The host.</param>
/// <param name="Kind">Isolated or remote.</param>
/// <param name="Name">Its name (isolated hosts: their group key until renamed).</param>
/// <param name="State">Its state.</param>
/// <param name="Version">The host program's version it last reported.</param>
/// <param name="Os">The OS it last reported.</param>
/// <param name="Arch">The process architecture it last reported.</param>
/// <param name="Machine">The machine it runs on.</param>
/// <param name="LastSeen">When it last sent its status.</param>
/// <param name="Connections">The connections that run in it.</param>
/// <param name="Resources">Its resources, while it runs.</param>
/// <param name="IsolationGroupKey">Its group key (isolated hosts, IHO §6.1).</param>
/// <param name="BackupHost">Its backup host (remote hosts, T4.02).</param>
/// <param name="Enabled">Whether it may run.</param>
public sealed record HostInfo(HostId Id, HostKind Kind, LocalizedName Name, HostState State, string? Version, string? Os, string? Arch,
    string? Machine, DateTimeOffset? LastSeen, IReadOnlyList<ConnectionId> Connections, HostResourceStatus? Resources,
    string? IsolationGroupKey, HostId? BackupHost, bool Enabled)
{
    /// <summary>Gets the version of its stored row (<c>If-Match</c> of <c>PATCH /api/v1/hosts/{id}</c>).</summary>
    public long RowVersion { get; init; }

    /// <summary>Gets the restarts after failures since the node started.</summary>
    public int Restarts { get; init; }

    /// <summary>Gets the address a remote host's link comes from (while connected).</summary>
    public string? Address { get; init; }

    /// <summary>Gets since when a remote host is unavailable.</summary>
    public DateTimeOffset? UnavailableSince { get; init; }

    /// <summary>Gets the buffered observations a remote host dropped because its buffer was full (IHO §10), as it last reported.</summary>
    public long BufferDropped { get; init; }

    /// <summary>Gets when a remote host's certificate ends (it renews it at 2/3 of its validity, IHO §8).</summary>
    public DateTimeOffset? CertificateNotAfter { get; init; }
}

/// <summary>An entry of a host's timeline (<c>wp_integrations.host_events</c>): starts, crashes, link drops, administrator actions.</summary>
/// <param name="At">When it happened.</param>
/// <param name="Kind">What happened (<see cref="HostTimelineEvent.Kind"/>).</param>
/// <param name="Detail">A short text for administrators.</param>
public sealed record HostTimelineEntry(DateTimeOffset At, string Kind, string Detail)
{
    /// <summary>Gets the exit code of an <c>exited</c> entry.</summary>
    public int? ExitCode { get; init; }

    /// <summary>Gets the last lines the host wrote on stderr, for an <c>exited</c> entry.</summary>
    public IReadOnlyList<string> StderrTail { get; init; } = [];
}

/// <summary>A change of a host's settings (<c>PATCH /api/v1/hosts/{id}</c>); <see langword="null"/> leaves a field as it is.</summary>
/// <param name="Name">The new name.</param>
/// <param name="Enabled">Whether it may run.</param>
public sealed record HostUpdate(LocalizedName? Name, bool? Enabled)
{
    /// <summary>Gets whether the backup host changes (to <see cref="BackupHost"/>; <see langword="null"/> removes it). Remote hosts only (IHO §9).</summary>
    public bool ChangesBackupHost { get; init; }

    /// <summary>Gets the new backup host: another remote host its connections start on after <c>Hosts:FailoverDelay</c> unavailable.</summary>
    public HostId? BackupHost { get; init; }
}

/// <summary>
/// The integration hosts of the site (IHO §7): the isolated hosts of this node, and (T4.02) the remote hosts. Their settings
/// (name, enabled) and timeline are stored in <c>wp_integrations.hosts</c> and <c>host_events</c>.
/// </summary>
public interface IHostRegistry
{
    /// <summary>Gets every host: those running or stored.</summary>
    IReadOnlyList<HostInfo> All { get; }

    /// <summary>A host.</summary>
    /// <param name="id">The host.</param>
    /// <returns>It, or <c>iho.host.not_found</c>.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Name fixed by spec IHO §7.")]
    Result<HostInfo> Get(HostId id);

    /// <summary>Raised when a host changed (state, resources, settings). Handlers must not block.</summary>
    event Action<HostInfo>? Changed;

    /// <summary>Restarts a host: an isolated host is killed and started, its connections initialized again in it.</summary>
    /// <param name="id">The host.</param>
    /// <param name="actor">Who asks.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success, <c>iho.host.not_found</c>, or <c>iho.host.disabled</c>.</returns>
    Task<Result> RestartAsync(HostId id, UserId actor, CancellationToken ct);

    /// <summary>Enables or disables a host (disabled: stopped, its connections faulted with <c>irt.host.disabled</c>).</summary>
    /// <param name="id">The host.</param>
    /// <param name="enabled">Whether it may run.</param>
    /// <param name="actor">Who asks.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success or <c>iho.host.not_found</c>.</returns>
    Task<Result> SetEnabledAsync(HostId id, bool enabled, UserId actor, CancellationToken ct);

    /// <summary>Changes a host's settings.</summary>
    /// <param name="id">The host.</param>
    /// <param name="update">What changes.</param>
    /// <param name="expectedVersion">The row version the caller saw (<c>If-Match</c>), if any.</param>
    /// <param name="actor">Who asks.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The host, <c>iho.host.not_found</c>, or a version conflict.</returns>
    Task<Result<HostInfo>> UpdateAsync(HostId id, HostUpdate update, long? expectedVersion, UserId actor, CancellationToken ct);

    /// <summary>
    /// Deletes a remote host (IHO §14, design D6): refused (<c>iho.host.in_use</c>) while connections are placed on it or another
    /// host names it as its backup. Its certificates are revoked, its live session ends, and the deletion is audited.
    /// </summary>
    /// <param name="id">The host.</param>
    /// <param name="actor">Who deletes it.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>Success, or <c>iho.host.not_found</c> / <c>iho.host.in_use</c>.</returns>
    Task<Result> DeleteAsync(HostId id, UserId actor, CancellationToken ct);

    /// <summary>The timeline of a host, oldest first.</summary>
    /// <param name="id">The host.</param>
    /// <param name="from">From (inclusive).</param>
    /// <param name="until">Until (exclusive).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The entries, or <c>iho.host.not_found</c>.</returns>
    Task<Result<IReadOnlyList<HostTimelineEntry>>> TimelineAsync(HostId id, DateTimeOffset from, DateTimeOffset until, CancellationToken ct);
}

/// <summary>Starts the host registry at node start, before the connections (stored disabled hosts stay down from the start).</summary>
public interface IHostRegistryStartup
{
    /// <summary>Gets a value indicating whether the stored hosts are loaded: before, the registry does not know them.</summary>
    bool Loaded { get; }

    /// <summary>Loads the stored hosts and starts following what the hosts report.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task completing once the stored hosts are loaded.</returns>
    Task StartAsync(CancellationToken ct);
}
