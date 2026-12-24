using System.Text.Json;
using MessagePack;
using Watchpoint.Api.Contracts;
using Watchpoint.Identity.Contracts;

namespace Watchpoint.Commands.Contracts;

/// <summary>
/// Item of the <c>commands</c> and <c>approvals</c> topics (spec CMD §11): a command after a transition. Enumerations are
/// camelCase text; the issuer, arguments and failure are their REST JSON (<c>GET /api/v1/commands/{id}</c>).
/// </summary>
/// <param name="Id">The command id.</param>
/// <param name="ClientCommandId">The issuer's idempotency key.</param>
/// <param name="GroupId">The group, if any.</param>
/// <param name="DeviceId">The target device.</param>
/// <param name="Command">The command path.</param>
/// <param name="State">The state (camelCase).</param>
/// <param name="IssuerUser">The identity the command runs under.</param>
/// <param name="IssuerJson">The issuer as JSON.</param>
/// <param name="ArgumentsJson">The validated arguments as a JSON object.</param>
/// <param name="Reason">The reason, if any.</param>
/// <param name="EffectiveRisk">The effective risk (camelCase).</param>
/// <param name="Priority">The priority (camelCase).</param>
/// <param name="RequestedAt">When it was requested.</param>
/// <param name="QueuedAt">When it was queued.</param>
/// <param name="DispatchedAt">When it was dispatched.</param>
/// <param name="CompletedAt">When it reached its outcome.</param>
/// <param name="VerifiedAt">When its effect was verified or found missing.</param>
/// <param name="ExpiresAt">Not dispatched after this instant.</param>
/// <param name="ApprovalExpiresAt">The end of the approval window, for a four-eyes command.</param>
/// <param name="ApprovedBy">Who approved or refused it.</param>
/// <param name="Attempt">The dispatch attempt.</param>
/// <param name="FailureJson">Why it did not succeed, as JSON.</param>
/// <param name="IssuerUserName">The display name of <paramref name="IssuerUser"/>; <see langword="null"/> when unknown or deleted.</param>
/// <param name="ApprovedByName">The display name of <paramref name="ApprovedBy"/>; <see langword="null"/> when unknown or deleted.</param>
[MessagePackObject]
public sealed record CommandLiveItem(
    [property: Key(0)] Guid Id,
    [property: Key(1)] string? ClientCommandId,
    [property: Key(2)] Guid? GroupId,
    [property: Key(3)] Guid DeviceId,
    [property: Key(4)] string Command,
    [property: Key(5)] string State,
    [property: Key(6)] Guid IssuerUser,
    [property: Key(7)] string IssuerJson,
    [property: Key(8)] string ArgumentsJson,
    [property: Key(9)] string? Reason,
    [property: Key(10)] string EffectiveRisk,
    [property: Key(11)] string Priority,
    [property: Key(12)] DateTimeOffset RequestedAt,
    [property: Key(13)] DateTimeOffset? QueuedAt,
    [property: Key(14)] DateTimeOffset? DispatchedAt,
    [property: Key(15)] DateTimeOffset? CompletedAt,
    [property: Key(16)] DateTimeOffset? VerifiedAt,
    [property: Key(17)] DateTimeOffset ExpiresAt,
    [property: Key(18)] DateTimeOffset? ApprovalExpiresAt,
    [property: Key(19)] Guid? ApprovedBy,
    [property: Key(20)] int Attempt,
    [property: Key(21)] string? FailureJson,
    [property: Key(22)] string? IssuerUserName = null,
    [property: Key(23)] string? ApprovedByName = null)
{
    /// <summary>The item of <paramref name="command"/>.</summary>
    /// <param name="command">The command.</param>
    /// <param name="names">The display names.</param>
    /// <returns>The item.</returns>
    public static CommandLiveItem Of(Command command, IUserNames names)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(names);
        return new(
            command.Id.Value, command.ClientCommandId, command.GroupId?.Value, command.Target.Value, command.Path.Value, Camel(command.State),
            command.Issuer.Identity.Value, JsonSerializer.Serialize(command.Issuer, ApiJson.Options), JsonSerializer.Serialize(command.Arguments, ApiJson.Options),
            command.Reason, Camel(command.EffectiveRisk), Camel(command.Priority), command.RequestedAt, command.QueuedAt, command.DispatchedAt,
            command.CompletedAt, command.VerifiedAt, command.ExpiresAt, command.Approval?.RequestExpiresAt, command.Approval?.ApprovedBy?.Value,
            command.Attempt, command.Failure is { } failure ? JsonSerializer.Serialize(failure, ApiJson.Options) : null,
            names.NameOf(command.Issuer.Identity), names.NameOf(command.Approval?.ApprovedBy));
    }

    internal static string Camel<T>(T value)
        where T : struct, Enum
    {
        var text = value.ToString();
        return char.ToLowerInvariant(text[0]) + text[1..];
    }
}

/// <summary>Item of the <c>commandGroups</c> topic (spec CMD §11): a group's counters; the children are read with <c>GET /api/v1/command-groups/{id}</c>.</summary>
/// <param name="Id">The group id.</param>
/// <param name="Command">The command path.</param>
/// <param name="IssuerUser">The identity the group runs under.</param>
/// <param name="RequestedAt">When it was requested.</param>
/// <param name="Total">The targets.</param>
/// <param name="Succeeded">Children that succeeded.</param>
/// <param name="Failed">Children that failed, expired or were cancelled.</param>
/// <param name="TimedOut">Children that timed out.</param>
/// <param name="Verified">Children whose effect was verified.</param>
/// <param name="Unverified">Children whose effect was not seen in time.</param>
/// <param name="Rejected">Children refused by validation or approval.</param>
/// <param name="Pending">Children not terminal yet.</param>
/// <param name="RetryOf">The group it retries, if any.</param>
/// <param name="CompletedAt">When every child became terminal.</param>
/// <param name="IssuerUserName">The display name of <paramref name="IssuerUser"/>; <see langword="null"/> when unknown or deleted.</param>
[MessagePackObject]
public sealed record CommandGroupLiveItem(
    [property: Key(0)] Guid Id,
    [property: Key(1)] string Command,
    [property: Key(2)] Guid IssuerUser,
    [property: Key(3)] DateTimeOffset RequestedAt,
    [property: Key(4)] int Total,
    [property: Key(5)] int Succeeded,
    [property: Key(6)] int Failed,
    [property: Key(7)] int TimedOut,
    [property: Key(8)] int Verified,
    [property: Key(9)] int Unverified,
    [property: Key(10)] int Rejected,
    [property: Key(11)] int Pending,
    [property: Key(12)] Guid? RetryOf,
    [property: Key(13)] DateTimeOffset? CompletedAt,
    [property: Key(14)] string? IssuerUserName = null)
{
    /// <summary>The item of <paramref name="group"/>.</summary>
    /// <param name="group">The group.</param>
    /// <param name="names">The display names.</param>
    /// <returns>The item.</returns>
    public static CommandGroupLiveItem Of(CommandGroup group, IUserNames names)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(names);
        var c = group.Counters;
        return new(group.Id.Value, group.Path.Value, group.Issuer.Identity.Value, group.RequestedAt, c.Total, c.Succeeded, c.Failed, c.TimedOut,
            c.Verified, c.Unverified, c.Rejected, c.Pending, group.RetryOf?.Value, group.CompletedAt,
            names.NameOf(group.Issuer.Identity));
    }
}
