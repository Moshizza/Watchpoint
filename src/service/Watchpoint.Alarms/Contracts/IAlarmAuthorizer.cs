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

    /// <summary>The members of a user group.</summary>
    /// <param name="group">The group.</param>
    /// <returns>The members; empty for an unknown group.</returns>
    IReadOnlyCollection<UserId> MembersOf(UserGroupId group);
}

/// <summary>A right on an alarm.</summary>
/// <param name="Allowed">Whether the identity holds it.</param>
/// <param name="MaxDuration">For how long at most, for <c>alarms.shelve</c>; <see langword="null"/> when the grants set no limit.</param>
public readonly record struct AlarmRight(bool Allowed, TimeSpan? MaxDuration = null);
