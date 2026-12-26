using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Rights.Contracts;

/// <summary>Errors of the rights module (spec RGT §13).</summary>
public static class RightsErrors
{
    /// <summary>The code of <see cref="CalendarUnknown"/>.</summary>
    public const string CalendarUnknownCode = "rights.grant.calendar_unknown";

    /// <summary>Unknown permission.</summary>
    public const string PermissionUnknownCode = "rights.permission.unknown";

    /// <summary>Scope not valid for the permission.</summary>
    public const string InvalidScopeCode = "rights.grant.invalid_scope";

    /// <summary>Constraint not allowed for the permission.</summary>
    public const string ConstraintNotAllowedCode = "rights.grant.constraint_not_allowed";

    /// <summary>The value of a constraint is out of its range.</summary>
    public const string ConstraintValueCode = "rights.grant.constraint_value";

    /// <summary>Two grants with the same identity.</summary>
    public const string DuplicateCode = "rights.grant.duplicate";

    /// <summary>Outside the grant schedule.</summary>
    public const string OutsideScheduleCode = "rights.outside_schedule";

    /// <summary>Client kind not allowed.</summary>
    public const string ClientKindCode = "rights.client_kind";

    /// <summary>User group not found.</summary>
    public const string GroupNotFoundCode = "rights.group.not_found";

    /// <summary>Users cannot change their own rights.</summary>
    public const string SelfChangeForbiddenCode = "rights.self_change_forbidden";

    /// <summary>The actor could not give this grant (spec RGT §10).</summary>
    public const string EscalationDeniedCode = "rights.escalation.denied";

    /// <summary>A copy has more than 2,000 targets.</summary>
    public const string CopyTooManyTargetsCode = "rights.copy.too_many_targets";

    /// <summary>A target's rights changed since the preview.</summary>
    public const string CopyStalePreviewCode = "rights.copy.stale_preview";

    /// <summary>The preview is older than 15 minutes, or unknown.</summary>
    public const string CopyPreviewExpiredCode = "rights.copy.preview_expired";

    /// <summary>A target's rights changed since the operation to undo.</summary>
    public const string CopyUndoConflictCode = "rights.copy.undo_conflict";

    /// <summary>The copy operation was not found.</summary>
    public const string CopyNotFoundCode = "rights.copy.not_found";

    /// <summary>The source user (or a compared user) was not found.</summary>
    public const string CopySourceUnknownCode = "rights.copy.source_unknown";

    /// <summary>The operation was already undone (or is an undo).</summary>
    public const string CopyAlreadyUndoneCode = "rights.copy.already_undone";

    /// <summary>Skip reason: the actor could not give the grant.</summary>
    public const string CopyActorLacksPermissionCode = "rights.copy.actor_lacks_permission";

    /// <summary>Skip reason: a scope mapping names an object that does not exist.</summary>
    public const string CopyScopeNotTranslatableCode = "rights.copy.scope_not_translatable";

    /// <summary>Skip reason: the target is an administrator.</summary>
    public const string CopyTargetAdministratorCode = "rights.copy.target_administrator";

    /// <summary>Skip reason: the target is disabled.</summary>
    public const string CopyTargetDisabledCode = "rights.copy.target_disabled";

    /// <summary>Skip reason: the target is the source.</summary>
    public const string CopyTargetIsSourceCode = "rights.copy.target_is_source";

    /// <summary>Skip reason: the target user does not exist.</summary>
    public const string CopyTargetUnknownCode = "rights.copy.target_unknown";

    /// <summary>Warning: targets gain a sensitive permission (args <c>permission</c>, <c>count</c>).</summary>
    public const string CopyWarningSensitiveGainedCode = "rights.copy.warning.sensitive_gained";

    /// <summary>Warning: targets gain configuration permissions (args <c>count</c>).</summary>
    public const string CopyWarningConfigurationGainedCode = "rights.copy.warning.configuration_gained";

    /// <summary>Warning: a constraint is relaxed for targets (args <c>permission</c>, <c>constraint</c>, <c>count</c>).</summary>
    public const string CopyWarningConstraintsRelaxedCode = "rights.copy.warning.constraints_relaxed";

    /// <summary>Warning: targets are not changed by the copy (args <c>count</c>).</summary>
    public const string CopyWarningNoChangeCode = "rights.copy.warning.no_change";

    /// <summary>Warning: a scope reference has no mapping and is kept as is (args <c>kind</c>, <c>id</c>).</summary>
    public const string CopyWarningUntranslatedCode = "rights.copy.warning.untranslated";

    /// <summary>Warning: a location is mapped to a location of another kind (args <c>from</c>, <c>to</c>).</summary>
    public const string CopyWarningLocationKindCode = "rights.copy.warning.location_kind_changed";

    /// <summary>The maximum number of targets of one copy (spec RGT §8.1).</summary>
    public const int MaxCopyTargets = 2000;

    /// <summary>This node has not been able to read the rights for a minute; only reading goes on (spec RGT §11.1).</summary>
    public const string UnconfirmedCode = "rights.unconfirmed";

    /// <summary><c>rights.unconfirmed</c>.</summary>
    /// <returns>The error.</returns>
    public static Error Unconfirmed() => Error.Create(ErrorKind.Unavailable, UnconfirmedCode);

    /// <summary>Unknown permission.</summary>
    /// <param name="code">The code.</param>
    /// <returns>The error.</returns>
    public static Error PermissionUnknown(string code) => Error.Create(ErrorKind.Validation, PermissionUnknownCode, ("permission", code));

    /// <summary>Invalid scope.</summary>
    /// <param name="permission">The permission.</param>
    /// <param name="reason">What is wrong.</param>
    /// <returns>The error.</returns>
    public static Error InvalidScope(string permission, string reason) => Error.Create(ErrorKind.Validation, InvalidScopeCode, ("permission", permission), ("reason", reason));

    /// <summary>Constraint not allowed.</summary>
    /// <param name="permission">The permission.</param>
    /// <param name="constraint">The constraint.</param>
    /// <returns>The error.</returns>
    public static Error ConstraintNotAllowed(string permission, ConstraintKind constraint) => Error.Create(ErrorKind.Validation, ConstraintNotAllowedCode, ("permission", permission), ("constraint", constraint.ToString()));

    /// <summary>A constraint out of its range.</summary>
    /// <param name="permission">The permission.</param>
    /// <param name="constraint">The constraint.</param>
    /// <param name="min">The lowest value.</param>
    /// <param name="max">The highest value.</param>
    /// <returns>The error.</returns>
    public static Error ConstraintValue(string permission, ConstraintKind constraint, int min, int max) =>
        Error.Create(ErrorKind.Validation, ConstraintValueCode, ("permission", permission), ("constraint", constraint.ToString()), ("min", min), ("max", max));

    /// <summary>Duplicate grant.</summary>
    /// <param name="permission">The permission.</param>
    /// <returns>The error.</returns>
    public static Error Duplicate(string permission) => Error.Create(ErrorKind.Conflict, DuplicateCode, ("permission", permission));

    /// <summary>Group not found.</summary>
    /// <param name="id">The id.</param>
    /// <returns>The error.</returns>
    public static Error GroupNotFound(UserGroupId id) => Error.Create(ErrorKind.NotFound, GroupNotFoundCode, ("id", id.Value.ToString()));

    /// <summary>Users cannot change their own rights.</summary>
    /// <returns>The error.</returns>
    public static Error SelfChangeForbidden() => Error.Create(ErrorKind.Forbidden, SelfChangeForbiddenCode);

    /// <summary>The actor could not give a grant.</summary>
    /// <param name="permission">The permission.</param>
    /// <param name="reason"><c>permission_not_held</c>, <c>schedule_not_held</c>, <c>scope_wider</c>, <c>constraints_weaker</c>, <c>rights_edit_required</c>, <c>actor_unknown</c>.</param>
    /// <returns>The error.</returns>
    public static Error EscalationDenied(string permission, string reason) =>
        Error.Create(ErrorKind.Forbidden, EscalationDeniedCode, ("permission", permission), ("reason", reason));

    /// <summary>Too many targets.</summary>
    /// <param name="count">The number of targets.</param>
    /// <returns>The error.</returns>
    public static Error CopyTooManyTargets(int count) => Error.Create(ErrorKind.Validation, CopyTooManyTargetsCode, ("count", count), ("max", MaxCopyTargets));

    /// <summary>Stale preview.</summary>
    /// <param name="users">The targets whose rights changed.</param>
    /// <returns>The error.</returns>
    public static Error CopyStalePreview(int users) => Error.Create(ErrorKind.Conflict, CopyStalePreviewCode, ("users", users));

    /// <summary>Expired or unknown preview.</summary>
    /// <returns>The error.</returns>
    public static Error CopyPreviewExpired() => Error.Create(ErrorKind.NotFound, CopyPreviewExpiredCode);

    /// <summary>Undo conflict.</summary>
    /// <param name="users">The targets whose rights changed.</param>
    /// <returns>The error.</returns>
    public static Error CopyUndoConflict(int users) => Error.Create(ErrorKind.Conflict, CopyUndoConflictCode, ("users", users));

    /// <summary>Unknown operation.</summary>
    /// <param name="id">The operation id.</param>
    /// <returns>The error.</returns>
    public static Error CopyNotFound(Guid id) => Error.Create(ErrorKind.NotFound, CopyNotFoundCode, ("id", id.ToString()));

    /// <summary>Unknown source user.</summary>
    /// <param name="id">The user id.</param>
    /// <returns>The error.</returns>
    public static Error CopySourceUnknown(UserId id) => Error.Create(ErrorKind.NotFound, CopySourceUnknownCode, ("id", id.Value.ToString()));

    /// <summary>Already undone.</summary>
    /// <param name="id">The operation id.</param>
    /// <returns>The error.</returns>
    public static Error CopyAlreadyUndone(Guid id) => Error.Create(ErrorKind.Conflict, CopyAlreadyUndoneCode, ("id", id.ToString()));

    /// <summary>A grant names a calendar that does not exist or is being deleted.</summary>
    /// <param name="kind">Validation for a request, conflict for a publish that was valid when it was checked.</param>
    /// <param name="calendar">The calendar key.</param>
    /// <returns>The error.</returns>
    public static Error CalendarUnknown(ErrorKind kind, string calendar) => Error.Create(kind, CalendarUnknownCode, ("calendar", calendar));
}
