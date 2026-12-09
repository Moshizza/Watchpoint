using Watchpoint.Alarms.Contracts;

namespace Watchpoint.Alarms.Internal.Service;

/// <summary>Permission names of the operator actions (spec ALM §7.3).</summary>
internal static class AlarmPermissionNames
{
    public const string Acknowledge = "alarms.acknowledge";
    public const string Comment = "alarms.comment";
    public const string Transfer = "alarms.transfer";
    public const string Shelve = "alarms.shelve";
    public const string Close = "alarms.close";
}

/// <summary>What an actor may do to an alarm (ALM §7.3). The M2 fallback grants everything to an authenticated user except long shelving and closing without a report; RGT replaces it in M3.</summary>
internal interface IAlarmPermissions
{
    /// <summary>Whether the actor holds a permission for the alarm.</summary>
    /// <param name="actor">The actor.</param>
    /// <param name="permission">The permission, an <see cref="AlarmPermissionNames"/> constant.</param>
    /// <param name="alarm">The alarm.</param>
    /// <returns><see langword="true"/> when granted.</returns>
    bool Allows(AlarmActor actor, string permission, Alarm alarm);

    /// <summary>The longest the actor may shelve the alarm; <see langword="null"/> for the rule's limit.</summary>
    /// <param name="actor">The actor.</param>
    /// <param name="alarm">The alarm.</param>
    /// <returns>The limit.</returns>
    TimeSpan? MaxShelve(AlarmActor actor, Alarm alarm);

    /// <summary>Whether the actor may close the alarm without the report its rule requires.</summary>
    /// <param name="actor">The actor.</param>
    /// <param name="alarm">The alarm.</param>
    /// <returns><see langword="true"/> when allowed.</returns>
    bool MayCloseWithoutReport(AlarmActor actor, Alarm alarm);
}

/// <summary>The M2 fallback of <see cref="IAlarmPermissions"/>.</summary>
internal sealed class FallbackAlarmPermissions : IAlarmPermissions
{
    /// <summary>The longest shelving without RGT.</summary>
    public static readonly TimeSpan MaxShelveFallback = TimeSpan.FromHours(1);

    /// <inheritdoc />
    public bool Allows(AlarmActor actor, string permission, Alarm alarm) => actor.User is not null;

    /// <inheritdoc />
    public TimeSpan? MaxShelve(AlarmActor actor, Alarm alarm) => MaxShelveFallback;

    /// <inheritdoc />
    public bool MayCloseWithoutReport(AlarmActor actor, Alarm alarm) => false;
}
