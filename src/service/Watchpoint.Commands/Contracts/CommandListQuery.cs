using Watchpoint.Kernel.Ids;

namespace Watchpoint.Commands.Contracts;

/// <summary>The filters of <see cref="ICommandService.List"/> (spec CMD §11); every filter given must match.</summary>
/// <param name="Issuer">Only the commands issued under this identity (<c>mine=true</c>).</param>
/// <param name="Device">Only the commands to this device.</param>
/// <param name="States">Only the commands in one of these states.</param>
/// <param name="From">Only the commands requested at or after this instant.</param>
/// <param name="To">Only the commands requested before this instant.</param>
/// <param name="Group">Only the children of this group.</param>
/// <param name="Within">Only the commands to these devices (the caller's visible scope), <see langword="null"/> for all.</param>
/// <param name="Own">With <paramref name="Within"/>: also the commands issued under this identity, to any device.</param>
public sealed record CommandListQuery(
    UserId? Issuer = null,
    DeviceId? Device = null,
    IReadOnlySet<CommandState>? States = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    CommandId? Group = null,
    IReadOnlySet<DeviceId>? Within = null,
    UserId? Own = null)
{
    /// <summary>Whether <paramref name="command"/> passes every filter.</summary>
    /// <param name="command">The command.</param>
    /// <returns><see langword="true"/> when it matches.</returns>
    public bool Matches(Command command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return (Issuer is not { } issuer || command.Issuer.Identity == issuer)
            && (Device is not { } device || command.Target == device)
            && (States is not { } states || states.Contains(command.State))
            && (From is not { } from || command.RequestedAt >= from)
            && (To is not { } to || command.RequestedAt < to)
            && (Group is not { } group || command.GroupId == group)
            && (Within is not { } within || within.Contains(command.Target) || (Own is { } own && command.Issuer.Identity == own));
    }
}
