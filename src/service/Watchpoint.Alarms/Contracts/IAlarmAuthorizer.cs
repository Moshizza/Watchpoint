using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Alarms.Contracts;

/// <summary>
/// The rights hook of the alarms (spec ALM §7.3), implemented by the host over RGT: what an identity may do with an alarm, a person or the
/// identity an automation acts as. Called on the workers of the partitions: in memory, no I/O.
/// </summary>
public interface IAlarmAuthorizer
{
    /// <summary>Gets why the actions of people wait: this node may not know that a right was taken away (spec RGT §11.1); else <see langword="null"/>.</summary>
    Error? Unconfirmed { get; }

    /// <summary>Whether an identity holds a right for the place of an alarm (its device, else the system) and its priority, now.</summary>
    /// <param name="identity">The identity.</param>
    /// <param name="permission">The right, a constant of <see cref="AlarmPermissions"/>.</param>
    /// <param name="alarm">The alarm.</param>
    /// <param name="client">The client of a person; <see langword="null"/> without one.</param>
    /// <returns>The decision.</returns>
    AlarmRight Decide(UserId identity, string permission, Alarm alarm, ClientKind? client = null);

    /// <summary>
    /// The alarms <see cref="Decide"/> lets an identity see, for a query over many of them: those of which one part covers the place and the priority.
    /// The audience of an alarm comes on top.
    /// </summary>
    /// <param name="identity">The identity.</param>
    /// <returns>The parts; empty when it sees none.</returns>
    IReadOnlyList<AlarmSight> SightOf(UserId identity);

    /// <summary>The name of a user group now, for an alarm it owns: whoever may read the alarm may read it.</summary>
    /// <param name="group">The group.</param>
    /// <param name="language">The language of the reader.</param>
    /// <returns>The name, or <see langword="null"/> when the group is unknown or deleted.</returns>
    string? GroupName(UserGroupId group, string language);

    /// <summary>The members of a user group.</summary>
    /// <param name="group">The group.</param>
    /// <returns>The members; empty for an unknown group.</returns>
    IReadOnlyCollection<UserId> MembersOf(UserGroupId group);
}

/// <summary>Alarms an identity may see (spec ALM §13).</summary>
/// <param name="Devices">Those of these devices; <see langword="null"/> for every device.</param>
/// <param name="WithoutDevice">System alarms too.</param>
/// <param name="MinPriority">The most urgent priority.</param>
/// <param name="MaxPriority">The least urgent priority.</param>
public sealed record AlarmSight(IReadOnlySet<DeviceId>? Devices, bool WithoutDevice = false, int MinPriority = 1, int MaxPriority = 1000);

/// <summary>A right on an alarm.</summary>
/// <param name="Allowed">Whether the identity holds it.</param>
/// <param name="MaxDuration">For how long at most, for <c>alarms.shelve</c>; <see langword="null"/> when the grants set no limit.</param>
public readonly record struct AlarmRight(bool Allowed, TimeSpan? MaxDuration = null);
