using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Commands.Contracts;

/// <summary>The error codes of the commands module (spec CMD §13).</summary>
public static class CommandErrors
{
    /// <summary><c>commands.target.not_found</c>: no such device.</summary>
    /// <param name="id">The device.</param>
    /// <returns>The error.</returns>
    public static Error TargetNotFound(DeviceId id) => Error.NotFound("commands.target.not_found", ("deviceId", id.Value));

    /// <summary><c>commands.target.disabled</c>: the device is disabled.</summary>
    /// <param name="id">The device.</param>
    /// <returns>The error.</returns>
    public static Error TargetDisabled(DeviceId id) => Error.Unprocessable("commands.target.disabled", ("deviceId", id.Value));

    /// <summary><c>commands.target.orphaned</c>: the device is no longer reported by its system.</summary>
    /// <param name="id">The device.</param>
    /// <returns>The error.</returns>
    public static Error TargetOrphaned(DeviceId id) => Error.Unprocessable("commands.target.orphaned", ("deviceId", id.Value));

    /// <summary><c>commands.target.not_ready</c>: the connection does not have the device, or not yet; the command was not sent (CMD §7 step 5).</summary>
    /// <returns>The error.</returns>
    public static Error TargetNotReady() => Error.Unprocessable("commands.target.not_ready");

    /// <summary><c>commands.not_supported</c>: the command's capability is unsupported by this device.</summary>
    /// <param name="path">The command path.</param>
    /// <returns>The error.</returns>
    public static Error NotSupported(string path) => Error.Unprocessable("commands.not_supported", ("path", path));

    /// <summary><c>commands.client_kind_not_allowed</c>: the user's client may not run the command.</summary>
    /// <param name="clientKind">The client kind.</param>
    /// <returns>The error.</returns>
    public static Error ClientKindNotAllowed(string clientKind) => Error.Forbidden("commands.client_kind_not_allowed", ("clientKind", clientKind));

    /// <summary><c>commands.outside_schedule</c>: the grant does not apply now (returned by the authorizer).</summary>
    /// <returns>The error.</returns>
    public static Error OutsideSchedule() => Error.Forbidden("commands.outside_schedule");

    /// <summary><c>commands.reason.required</c>.</summary>
    /// <returns>The error.</returns>
    public static Error ReasonRequired() => Error.Validation("commands.reason.required", [FieldError.Create("/reason", ErrorCode.FromTrusted("commands.reason.required"))]);

    /// <summary><c>commands.step_up.not_possible</c>: the right asks for a fresh proof at each use, which only a person can give.</summary>
    /// <returns>The error.</returns>
    public static Error StepUpNotPossible() => Error.Forbidden("commands.step_up.not_possible");

    /// <summary><c>commands.connection.missing</c>: the device's server has no connection.</summary>
    /// <param name="id">The device.</param>
    /// <returns>The error.</returns>
    public static Error ConnectionMissing(DeviceId id) => Error.Unprocessable("commands.connection.missing", ("deviceId", id.Value));

    /// <summary><c>commands.not_before.too_far</c>.</summary>
    /// <param name="maxHours">The limit in hours.</param>
    /// <returns>The error.</returns>
    public static Error NotBeforeTooFar(int maxHours) => Error.Create(ErrorKind.Validation, "commands.not_before.too_far", ("maxHours", maxHours));

    /// <summary>More targets than one request can have; with <c>max</c> and <c>count</c>.</summary>
    public const string GroupTooLargeCode = "commands.group.too_large";

    /// <summary><c>commands.group.too_large</c>.</summary>
    /// <param name="max">The limit.</param>
    /// <param name="count">The number of targets.</param>
    /// <returns>The error.</returns>
    public static Error GroupTooLarge(int max, int count) => Error.Create(ErrorKind.Validation, GroupTooLargeCode, ("max", max), ("count", count));

    /// <summary><c>commands.key_reused</c>: the client key belongs to another request of the last 24 h.</summary>
    /// <returns>The error.</returns>
    public static Error KeyReused() => Error.Conflict("commands.key_reused");

    /// <summary><c>commands.group.key_reused</c>: the client key belongs to another request of the last 24 h.</summary>
    /// <returns>The error.</returns>
    public static Error GroupKeyReused() => Error.Conflict("commands.group.key_reused");

    /// <summary><c>commands.cancel.too_late</c>: the command is dispatched or finished.</summary>
    /// <param name="state">Its state.</param>
    /// <returns>The error.</returns>
    public static Error CancelTooLate(CommandState state) => Error.Conflict("commands.cancel.too_late", ("state", state.ToString()));

    /// <summary><c>commands.approval.self_forbidden</c>: the requester cannot approve their own command.</summary>
    /// <returns>The error.</returns>
    public static Error ApprovalSelfForbidden() => Error.Forbidden("commands.approval.self_forbidden");

    /// <summary><c>commands.approval.expired</c>: the approval window passed.</summary>
    /// <returns>The error.</returns>
    public static Error ApprovalExpired() => Error.Conflict("commands.approval.expired");

    /// <summary><c>commands.requester_right_lost</c>: the requester lost the right to this command while it waited.</summary>
    /// <returns>The error.</returns>
    public static Error RequesterRightLost() => Error.Conflict("commands.requester_right_lost");

    /// <summary><c>commands.approver_right_lost</c>: the approver lost the right to approve this command before it was sent.</summary>
    /// <returns>The error.</returns>
    public static Error ApproverRightLost() => Error.Conflict("commands.approver_right_lost");

    /// <summary><c>commands.approval.not_pending</c>: the command is not awaiting approval.</summary>
    /// <param name="state">Its state.</param>
    /// <returns>The error.</returns>
    public static Error ApprovalNotPending(CommandState state) => Error.Conflict("commands.approval.not_pending", ("state", state.ToString()));

    /// <summary><c>commands.command.not_found</c>: no active command and none finished in the last 24 h, as far as this node knows. After a
    /// restart it does not know those that finished more than about a minute before: they are in the history (spec CMD §5).</summary>
    /// <param name="id">The command.</param>
    /// <returns>The error.</returns>
    public static Error CommandNotFound(CommandId id) => Error.NotFound("commands.command.not_found", ("commandId", id.Value));

    /// <summary>
    /// <c>commands.outcome_unknown</c>: the node stopped while the command was dispatched and it may not be repeated
    /// ("The outcome is unknown after a restart; check the device state", CMD §8).
    /// </summary>
    /// <returns>The error.</returns>
    public static Error OutcomeUnknown() => Error.Conflict("commands.outcome_unknown");

    /// <summary><c>commands.connection.down</c>: the device's connection is not connected (fail fast, CMD §7 step 3).</summary>
    /// <param name="state">The connection state.</param>
    /// <returns>The error.</returns>
    public static Error ConnectionDown(string state) => Error.Unprocessable("commands.connection.down", ("state", state));

    /// <summary><c>commands.connection.upgrading</c>: the connection is down because its package is being upgraded (fail fast, CMD §7 step 3).</summary>
    /// <returns>The error.</returns>
    public static Error ConnectionUpgrading() => Error.Unprocessable("commands.connection.upgrading");

    /// <summary><c>commands.connector.failed</c>: the connector threw instead of returning a result (CMD §7 step 5).</summary>
    /// <returns>The error.</returns>
    public static Error ConnectorFailed() => Error.Create(ErrorKind.Internal, "commands.connector.failed");

    /// <summary><c>commands.group.nothing_to_retry</c>: no child of the group failed, timed out or expired.</summary>
    /// <returns>The error.</returns>
    public static Error NothingToRetry() => Error.Conflict("commands.group.nothing_to_retry");
}
