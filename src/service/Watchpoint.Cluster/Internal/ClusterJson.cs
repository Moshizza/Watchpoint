using System.Text.Json;
using System.Text.Json.Serialization;

namespace Watchpoint.Cluster.Internal;

/// <summary>A lease value in <c>wp_leases</c> (spec CLU §5).</summary>
/// <param name="Owner">The owning node id.</param>
/// <param name="ExpiresAt">When the lease expires unless renewed (owner's clock).</param>
/// <param name="AcquiredAt">When it was acquired.</param>
/// <param name="Token">The fencing token; absent in the write that acquires the lease, whose revision is the token.</param>
/// <param name="TtlMs">The time to live in milliseconds.</param>
internal sealed record LeaseValue(Guid Owner, DateTimeOffset ExpiresAt, DateTimeOffset AcquiredAt, ulong? Token, long TtlMs);

/// <summary>A heartbeat in <c>wp_members</c> (spec CLU §4).</summary>
internal sealed record MemberValue(
    Guid Id,
    string Name,
    IReadOnlyList<string> Roles,
    string State,
    string Version,
    IReadOnlyList<string> Endpoints,
    string Os,
    DateTimeOffset Heartbeat,
    MemberLoad Load,
    Guid SiteId,
    string? Runtime = null,
    IReadOnlyList<Guid>? Hosts = null,
    DateTimeOffset? StandbyUntil = null);

/// <summary>The moves in <c>wp_placement</c> (spec CLU §9): those to do and those done a while ago.</summary>
internal sealed record MovesValue(IReadOnlyList<MoveValue> Moves);

/// <summary>A move of a lease.</summary>
/// <param name="Key">The lease key.</param>
/// <param name="From">Who gives it away.</param>
/// <param name="To">Who gets it.</param>
/// <param name="Token">The fencing token it had when the move was decided: the move is about that lease and no later one.</param>
/// <param name="At">When it was decided.</param>
/// <param name="Drain">Whether it empties a node that is drained: such a move ends with the order, and does not have to rest.</param>
internal sealed record MoveValue(string Key, Guid From, Guid To, ulong Token, DateTimeOffset At, bool Drain = false);

/// <summary>What people ordered, in <c>wp_placement</c> (spec CLU §9–§10).</summary>
/// <param name="Drains">The nodes to drain.</param>
/// <param name="Pins">The pins.</param>
internal sealed record OrdersValue(IReadOnlyList<DrainValue> Drains, IReadOnlyList<PinValue> Pins);

/// <summary>A node to drain.</summary>
/// <param name="Node">The node.</param>
/// <param name="By">Who ordered it.</param>
/// <param name="At">When.</param>
internal sealed record DrainValue(Guid Node, Guid By, DateTimeOffset At);

/// <summary>A connection that is to run on a node.</summary>
/// <param name="Connection">The connection.</param>
/// <param name="Node">The node.</param>
/// <param name="By">Who ordered it.</param>
/// <param name="At">When.</param>
internal sealed record PinValue(Guid Connection, Guid Node, Guid By, DateTimeOffset At);

/// <summary>The load in a heartbeat.</summary>
internal sealed record MemberLoad(double Cpu, long MemoryBytes, int Partitions, int Connections, int Devices, double EventRate, long Backlog = 0);

/// <summary>The JSON of the cluster KV values.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(LeaseValue))]
[JsonSerializable(typeof(MemberValue))]
[JsonSerializable(typeof(MovesValue))]
[JsonSerializable(typeof(OrdersValue))]
[JsonSerializable(typeof(Watchpoint.Cluster.Internal.Membership.JoinTokenRecord))]
[JsonSerializable(typeof(Watchpoint.Cluster.Internal.Membership.PeerValue))]
internal sealed partial class ClusterJsonContext : JsonSerializerContext;
