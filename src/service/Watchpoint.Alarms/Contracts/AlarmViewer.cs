using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Contracts;

/// <summary>What the audience check needs to know about a user (spec ALM §13).</summary>
/// <param name="Groups">The user groups the user belongs to.</param>
/// <param name="MinPriority">The most urgent priority the user's <c>alarms.view</c> grants cover (1 = all).</param>
/// <param name="MaxPriority">The least urgent priority they cover (1000 = all).</param>
/// <param name="SystemAlarms">Whether the user may see system alarms (no device) without an unrestricted scope.</param>
public sealed record AlarmViewer(IReadOnlySet<UserGroupId> Groups, int MinPriority = 1, int MaxPriority = 1000, bool SystemAlarms = false)
{
    /// <summary>Gets the viewer of a user without groups or restrictions (the M2 default).</summary>
    public static AlarmViewer Unrestricted { get; } = new(new HashSet<UserGroupId>());
}

/// <summary>Provides the <see cref="AlarmViewer"/> of a user: RGT groups and the <c>alarms.view</c> priority range (wired by the host).</summary>
public interface IAlarmViewerDirectory
{
    /// <summary>Gets the viewer facts of a user.</summary>
    /// <param name="user">The user.</param>
    /// <returns>The facts.</returns>
    AlarmViewer Viewer(UserId user);

    /// <summary>The name of a user group now, from memory, for an alarm it owns: whoever may read the alarm may read it.</summary>
    /// <param name="group">The group.</param>
    /// <param name="language">The language of the reader.</param>
    /// <returns>The name, or <see langword="null"/> when the group is unknown or deleted.</returns>
    string? GroupName(UserGroupId group, string language) => null;
}

/// <summary>Invalidates the audience cache when rights or group memberships change (spec ALM §13).</summary>
public interface IAlarmAudienceCache
{
    /// <summary>Forgets the cached viewers.</summary>
    /// <param name="users">The users whose rights or groups changed; <see langword="null"/> for everyone.</param>
    void Invalidate(IReadOnlyCollection<UserId>? users);
}
