using System.Security.Cryptography;
using System.Text;

namespace Watchpoint.Integrations.Hosting.Contracts;

/// <summary>
/// The isolated hosts of this node as the host registry sees them (IHO §7): what each runs, its state and resources, and the
/// administrator's actions on it. Changes are signalled through <see cref="IHostObserver"/>.
/// </summary>
public interface IIsolatedHostDirectory
{
    /// <summary>Gets the hosts this node created since it started (one per group key used), stopped ones included.</summary>
    IReadOnlyList<IsolatedHostSnapshot> Hosts { get; }

    /// <summary>The host with this id, if this node has it.</summary>
    /// <param name="hostId">The host id (<see cref="HostIds.Isolated"/>).</param>
    /// <returns>Its snapshot, or <see langword="null"/>.</returns>
    IsolatedHostSnapshot? Find(Guid hostId);

    /// <summary>Restarts a host by hand (also out of a crash loop): kill and start, its instances initialized again.</summary>
    /// <param name="hostId">The host id.</param>
    /// <returns>Whether this node has the host and it is enabled.</returns>
    bool Restart(Guid hostId);

    /// <summary>
    /// Enables or disables a host. A disabled host is stopped and not started again; its connections are faulted
    /// (<c>irt.host.disabled</c>) until it is enabled. A host this node has not created yet is disabled from its creation.
    /// </summary>
    /// <param name="hostId">The host id.</param>
    /// <param name="enabled">Whether it may run.</param>
    void SetEnabled(Guid hostId, bool enabled);
}

/// <summary>An isolated host at one moment (IHO §7).</summary>
/// <param name="Id">Its id: stable for its group key on this machine (<see cref="HostIds.Isolated"/>).</param>
/// <param name="GroupKey">Its group key (IHO §6.1).</param>
/// <param name="State">Its state.</param>
/// <param name="Enabled">Whether it may run.</param>
/// <param name="Connections">The connections whose instances run (or will run again) in it.</param>
/// <param name="Limits">The resource limits it runs with.</param>
/// <param name="Limiter">The resource limiter applying them.</param>
public sealed record IsolatedHostSnapshot(Guid Id, string GroupKey, HostState State, bool Enabled, IReadOnlyList<Guid> Connections, HostResourceLimits Limits,
    string Limiter)
{
    /// <summary>Gets the process id of the running host.</summary>
    public int? ProcessId { get; init; }

    /// <summary>Gets the host program's version, OS and architecture it reported (last session).</summary>
    public string? Version { get; init; }

    /// <summary>Gets the OS the host reported.</summary>
    public string? Os { get; init; }

    /// <summary>Gets the process architecture the host reported.</summary>
    public string? Arch { get; init; }

    /// <summary>Gets the restarts after failures since the node started.</summary>
    public int Restarts { get; init; }

    /// <summary>Gets the last resource status the host sent (every 10 s while ready).</summary>
    public IsolatedHostStatus? Status { get; init; }

    /// <summary>Gets when the host last sent its status.</summary>
    public DateTimeOffset? LastSeen { get; init; }
}

/// <summary>The resources a host reported (its periodic status, IHO §5.1).</summary>
/// <param name="CpuPercent">CPU use, percent of one core.</param>
/// <param name="WorkingSetBytes">Working set.</param>
/// <param name="ManagedBytes">Managed heap.</param>
/// <param name="Threads">Threads.</param>
/// <param name="BufferedObservations">Observations waiting for the node's acknowledgement.</param>
public sealed record IsolatedHostStatus(double CpuPercent, long WorkingSetBytes, long ManagedBytes, int Threads, long BufferedObservations);

/// <summary>Ids of integration hosts.</summary>
public static class HostIds
{
    private static readonly Guid _isolatedNamespace = new("5c0f6e8a-3b1d-4f52-9a7e-2d4b8c6a1e93");

    /// <summary>
    /// The id of the isolated host of a group key on a machine: a name-based UUID (RFC 9562 version 5), so a host keeps its id,
    /// name, enabled flag and timeline across node restarts.
    /// </summary>
    /// <param name="machine">The machine name.</param>
    /// <param name="groupKey">The group key.</param>
    /// <returns>The id.</returns>
    public static Guid Isolated(string machine, string groupKey)
    {
        ArgumentNullException.ThrowIfNull(machine);
        ArgumentNullException.ThrowIfNull(groupKey);
        var name = Encoding.UTF8.GetBytes(machine.ToUpperInvariant() + "|" + groupKey);
        var data = new byte[16 + name.Length];
        _isolatedNamespace.TryWriteBytes(data, bigEndian: true, out _);
        name.CopyTo(data, 16);
#pragma warning disable CA5350 // SHA-1 is what RFC 9562 version 5 specifies; not used for security.
        var hash = SHA1.HashData(data);
#pragma warning restore CA5350
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }
}
