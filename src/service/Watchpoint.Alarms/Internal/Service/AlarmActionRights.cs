using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Alarms.Internal.Service;

/// <summary>What a reader may do to an alarm (spec ALM §7.3).</summary>
/// <param name="Acknowledge">Acknowledge, and answer the steps of its procedure.</param>
/// <param name="Comment">Comment.</param>
/// <param name="Transfer">Transfer and take.</param>
/// <param name="Shelve">Shelve and unshelve.</param>
/// <param name="MaxShelveSeconds">For how long at most.</param>
/// <param name="Close">Close.</param>
/// <param name="CloseWithoutReport">Close without the report its rule asks for.</param>
internal sealed record AlarmRights(bool Acknowledge, bool Comment, bool Transfer, bool Shelve, double MaxShelveSeconds, bool Close, bool CloseWithoutReport);

/// <summary>
/// The rights of the actions on alarms (spec ALM §7.3): asked where the actor is signed in, and once more by the owner of the partition just
/// before the action runs, so that a right taken away meanwhile counts.
/// </summary>
/// <param name="authorizer">The rights.</param>
internal sealed class AlarmActionRights(IAlarmAuthorizer authorizer)
{
    /// <summary>The right an action needs.</summary>
    /// <param name="kind">The action.</param>
    /// <returns>The permission.</returns>
    public static string PermissionOf(AlarmActionVerb kind) => kind switch
    {
        AlarmActionVerb.Acknowledge or AlarmActionVerb.AnswerStep => AlarmPermissions.Acknowledge,
        AlarmActionVerb.Comment => AlarmPermissions.Comment,
        AlarmActionVerb.Transfer or AlarmActionVerb.Take => AlarmPermissions.Transfer,
        AlarmActionVerb.Shelve or AlarmActionVerb.Unshelve => AlarmPermissions.Shelve,
        AlarmActionVerb.Close or AlarmActionVerb.Finish => AlarmPermissions.Close,
        _ => throw new InvalidOperationException($"Unknown alarm action {kind}."),
    };

    /// <summary>Checks an action on one alarm.</summary>
    /// <param name="action">The action.</param>
    /// <param name="alarm">The alarm as it is now.</param>
    /// <returns>The action within the limits of the actor's rights, or why it is refused.</returns>
    public Result<AlarmAction> Check(AlarmAction action, Alarm alarm)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(alarm);
        var actor = action.Actor;

        // What the service does by itself goes on with the rights read last, as for commands (CMD §7.1).
        if (actor.Session is not null && authorizer.Unconfirmed is { } unconfirmed)
        {
            return unconfirmed;
        }

        // Hidden from the actor: as if it did not exist.
        if (actor.User is not { } user || !Sees(user, WorkstationOf(actor.WorkstationId), alarm))
        {
            return Error.NotFound(AlarmErrors.NotFound, ("id", alarm.Id.ToString()));
        }

        // A less urgent alarm can leave the sight of those who should act: that is nearly closing it. A small number is urgent.
        var permission = action.Kind != AlarmActionVerb.SetPriority ? PermissionOf(action.Kind)
            : action.Priority > alarm.Priority ? AlarmPermissions.Close : AlarmPermissions.Acknowledge;
        var right = Holds(actor, permission, alarm);
        if (!right.Allowed || (action.Kind == AlarmActionVerb.SetPriority && !Holds(actor, permission, alarm with { Priority = action.Priority!.Value }).Allowed))
        {
            return Error.Forbidden(AlarmErrors.Forbidden, ("permission", permission));
        }

        // Closing an alarm that nobody has answered for answers for it as well. A script always needs both rights: whether it works does not hang on who was faster.
        if (action.Kind == AlarmActionVerb.Finish && (actor.Script is not null || alarm.State is AlarmState.Active or AlarmState.ActiveResolved) && !Holds(actor, AlarmPermissions.Acknowledge, alarm).Allowed)
        {
            return Error.Forbidden(AlarmErrors.Forbidden, ("permission", AlarmPermissions.Acknowledge));
        }

        return action.Kind switch
        {
            AlarmActionVerb.Transfer when action.Owner is { } to && (to.User is null) != (to.Group is null) && !MaySee(to, alarm) => Error.Create(ErrorKind.Unprocessable, AlarmErrors.TransferTargetCannotSee),
            AlarmActionVerb.Shelve => action with { MaxShelve = right.MaxDuration },
            AlarmActionVerb.Close or AlarmActionVerb.Finish => action with { MayCloseWithoutReport = Holds(actor, AlarmPermissions.CloseWithoutReport, alarm).Allowed },
            _ => action,
        };
    }

    /// <summary>What a reader who sees an alarm may do to it, for the interface: the same answers as <see cref="Check"/> gives.</summary>
    /// <param name="reader">The reader.</param>
    /// <param name="alarm">The alarm.</param>
    /// <returns>The rights.</returns>
    public AlarmRights Of(AlarmActor reader, Alarm alarm)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        var shelve = Holds(reader, AlarmPermissions.Shelve, alarm);
        var longest = alarm.Policy.MaxShelve ?? AlarmLifecycle.DefaultMaxShelve;
        return new AlarmRights(
            Holds(reader, AlarmPermissions.Acknowledge, alarm).Allowed, Holds(reader, AlarmPermissions.Comment, alarm).Allowed,
            Holds(reader, AlarmPermissions.Transfer, alarm).Allowed, shelve.Allowed, (shelve.MaxDuration < longest ? shelve.MaxDuration.Value : longest).TotalSeconds,
            Holds(reader, AlarmPermissions.Close, alarm).Allowed, Holds(reader, AlarmPermissions.CloseWithoutReport, alarm).Allowed);
    }

    /// <summary>Whether an actor holds a right on an alarm.</summary>
    /// <param name="actor">The actor, not the system.</param>
    /// <param name="permission">The right.</param>
    /// <param name="alarm">The alarm.</param>
    /// <returns>The right.</returns>
    public AlarmRight Holds(AlarmActor actor, string permission, Alarm alarm) =>
        authorizer.Decide(actor.User!.Value, permission, alarm, actor.Session is null ? null : actor.ClientKind);

    /// <summary>
    /// Whether somebody sees an alarm (spec ALM §13): the right for its place and priority, and its audience. The one rule for the list, the counters,
    /// the details, the live topic, the popups and every action.
    /// </summary>
    /// <param name="user">Who.</param>
    /// <param name="workstation">The workstation of their session.</param>
    /// <param name="alarm">The alarm.</param>
    /// <returns><see langword="true"/> when they see it.</returns>
    public bool Sees(UserId user, WorkstationId? workstation, Alarm alarm)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        return Admits(user, workstation, alarm.Audience) && authorizer.Decide(user, AlarmPermissions.View, alarm).Allowed;
    }

    /// <summary>Whether an audience admits somebody: it is empty, or names one of their groups or the workstation of their session.</summary>
    /// <param name="user">Who.</param>
    /// <param name="workstation">The workstation.</param>
    /// <param name="audience">The audience.</param>
    /// <returns><see langword="true"/> when admitted.</returns>
    public bool Admits(UserId user, WorkstationId? workstation, AlarmAudience audience)
    {
        ArgumentNullException.ThrowIfNull(audience);
        return (audience.UserGroups.Count == 0 && audience.Workstations.Count == 0)
            || IsInOneOf(user, audience.UserGroups)
            || (workstation is { } w && audience.Workstations.Contains(w));
    }

    /// <summary>Whether somebody is a member of one of some groups.</summary>
    /// <param name="user">Who.</param>
    /// <param name="groups">The groups.</param>
    /// <returns><see langword="true"/> when they are.</returns>
    public bool IsInOneOf(UserId user, IReadOnlyList<UserGroupId> groups) => groups.Any(g => authorizer.MembersOf(g).Contains(user));

    /// <summary>The workstation of a session, from its token.</summary>
    /// <param name="workstation">The claim.</param>
    /// <returns>The workstation, or <see langword="null"/>.</returns>
    public static WorkstationId? WorkstationOf(string? workstation) => Guid.TryParse(workstation, out var w) && w != Guid.Empty ? WorkstationId.From(w) : null;

    /// <summary>Whether a new owner may see the alarm: the user, or at least one member of the group. At a workstation of the audience everyone may.</summary>
    private bool MaySee(AlarmOwner owner, Alarm alarm)
    {
        IReadOnlyCollection<UserId> people = owner.User is { } user ? [user] : owner.Group is { } group ? authorizer.MembersOf(group) : [];
        return people.Any(p => authorizer.Decide(p, AlarmPermissions.View, alarm).Allowed && (alarm.Audience.Workstations.Count > 0 || Admits(p, null, alarm.Audience)));
    }
}
