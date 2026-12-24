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

    /// <summary>
    /// Whether the node cannot know if a right was taken away. The commands of people wait then (<see cref="OfAPerson"/>); what the service
    /// does by itself goes on with the rights read last: an outage of the database must not stop the automations.
    /// </summary>
    public bool Unconfirmed => authorizer.MayMissChanges;

    /// <summary>Whether a person asked for the command or approved it.</summary>
    /// <param name="command">The command.</param>
    /// <returns><see langword="false"/> for what the service does by itself.</returns>
    public static bool OfAPerson(Command command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return command.Issuer is CommandIssuer.User or CommandIssuer.Federation || command.Approval?.ApprovedBy is not null;
    }

    /// <summary>
    /// Records the refusal as <c>commands.rejected</c> (spec AUD §4.1). It is in the event log already, so this is not cancelled: a node
    /// that stops must not lose the record.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <param name="refusal">Why.</param>
    /// <returns>A task.</returns>
    public async Task AuditAsync(Command command, Error refusal)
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
            [new AuditObjectRef("device", command.Target.Value)], null, details, AuditSeverity.Sensitive, command.Id.Value), CancellationToken.None).ConfigureAwait(false);
    }
}
