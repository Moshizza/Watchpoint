using System.Text.Json;
using Watchpoint.Audit.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Commands.Internal;

/// <summary>
/// The rights of a command that waited, in the queue or for its approval (spec CMD §7.1): the requester, and the approver if it had
/// one, must still hold theirs when it is approved and when it is sent.
/// </summary>
internal sealed class CommandRights(ICommandAuthorizer authorizer, IRegistryReader registry, ITypeCatalog types, IAuditSink? audit = null)
{
    /// <summary>
    /// Why the command may not go on, or <see langword="null"/>. Each right is looked up as it is now, for the time it was used: a
    /// schedule that ended while the command waited does not stop it, a right that was taken away does.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <returns>The error.</returns>
    public Error? RefusalOf(Command command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (registry.GetDevice(command.Target).TryGetValue(out var device, out _)
            && types.Get(device.Type).TryGetValue(out var type, out _)
            && type.Commands.TryGetValue(command.Path, out var definition)
            && !authorizer.Authorize(command.Issuer, device, definition, command.EffectiveRisk, command.Arguments, command.RequestedAt).Allowed)
        {
            return CommandErrors.RequesterRightLost();
        }

        return command.Approval is { ApprovedBy: { } approver, ApprovedAt: { } at } && !authorizer.CanApprove(approver, command, at)
            ? CommandErrors.ApproverRightLost()
            : null;
    }

    /// <summary>Records the refusal as <c>commands.rejected</c> (spec AUD §4.1).</summary>
    /// <param name="command">The command.</param>
    /// <param name="refusal">Why.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task AuditAsync(Command command, Error refusal, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(refusal);
        if (audit is null)
        {
            return;
        }

        var details = JsonSerializer.SerializeToElement(new Dictionary<string, string?>
        {
            ["code"] = refusal.Code.Value,
            ["path"] = command.Path.Value,
            ["requestedBy"] = command.Issuer.Identity.Value.ToString("D"),
            ["approvedBy"] = command.Approval?.ApprovedBy?.Value.ToString("D"),
        });
        await audit.WriteAsync(new AuditRecord(new AuditAction("commands.rejected"), AuditOutcome.Denied, AuditActor.System("commands"),
            [new AuditObjectRef("device", command.Target.Value)], null, details, AuditSeverity.Sensitive, command.Id.Value), ct).ConfigureAwait(false);
    }
}
