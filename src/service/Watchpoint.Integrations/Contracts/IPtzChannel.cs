using Watchpoint.Audit.Contracts;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Integrations.Contracts;

/// <summary>
/// The only way to move a camera (spec VID §7, IRT §7.8): one lock for each camera, on the node that runs its connection, whichever node is asked. The commands
/// <c>ptz.*</c> pass the same lock (<see cref="IConnectionCommandChannel.MoveCameraAsync"/>).
/// </summary>
public interface IPtzChannel
{
    /// <summary>Moves a camera when the caller has it, or gets it. A continuous move ends 1 s after the last word of the caller.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="camera">The camera.</param>
    /// <param name="operation">The operation.</param>
    /// <param name="caller">Who asks; the right to move the camera was checked before.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success, <see cref="PtzErrors.Locked"/>, or what the connector says.</returns>
    Task<Result> MoveAsync(ConnectionId connection, DeviceKey camera, PtzOperation operation, PtzCaller caller, CancellationToken ct);

    /// <summary>A client is gone: what it moves stops now. When somebody else moved the camera since, or it stands still, nothing happens.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="camera">The camera.</param>
    /// <param name="source">The client, <see cref="PtzCaller.Source"/>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success, or that the connection does not run.</returns>
    Task<Result> EndAsync(ConnectionId connection, DeviceKey camera, Guid source, CancellationToken ct);

    /// <summary>The caller lets go, and the next one need not wait. Whoever does not have the camera changes nothing.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="camera">The camera.</param>
    /// <param name="caller">Who lets go.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success, or that the connection does not run.</returns>
    Task<Result> LetGoAsync(ConnectionId connection, DeviceKey camera, PtzCaller caller, CancellationToken ct);

    /// <summary>Says who has a camera now.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="camera">The camera.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The state.</returns>
    Task<Result<PtzState>> GetStateAsync(ConnectionId connection, DeviceKey camera, CancellationToken ct);
}

/// <summary>Who moves a camera.</summary>
/// <param name="Actor">Who it is in the audit trail; its id says whether two callers are the same one.</param>
/// <param name="Name">The name others are shown.</param>
/// <param name="Priority">1 to 10; the higher one takes the camera.</param>
/// <param name="Source">Where the operations come from, e.g. one connection of a client: <paramref name="Number"/> counts for it alone.</param>
/// <param name="Number">The number of the operation of that source; an older one that arrives later is left out.</param>
public sealed record PtzCaller(AuditActor Actor, string Name, int Priority, Guid Source, long Number)
{
    /// <summary>The priority of an automation, a script or an alarm action.</summary>
    public const int AutomationPriority = 8;

    /// <summary>The priority of an automation for the safety of life.</summary>
    public const int SafetyPriority = 10;

    /// <summary>Gets who it is; the empty id for the service itself.</summary>
    public Guid Id => Actor.Id ?? Guid.Empty;
}

/// <summary>Who has a camera.</summary>
/// <param name="By">Their id, or <see langword="null"/> when nobody has it.</param>
/// <param name="Name">Their name.</param>
/// <param name="Until">When it is free if they do not move it any more.</param>
public sealed record PtzState(Guid? By, string? Name, DateTimeOffset? Until)
{
    /// <summary>Nobody has the camera.</summary>
    public static PtzState Free { get; } = new(null, null, null);
}

/// <summary>How long somebody keeps a camera they do not move any more (spec VID §12, <c>Video:PtzHoldTime</c>).</summary>
/// <param name="HoldTime">The time.</param>
public sealed record PtzOptions(TimeSpan HoldTime)
{
    /// <summary>30 seconds.</summary>
    public static PtzOptions Default { get; } = new(TimeSpan.FromSeconds(30));
}
