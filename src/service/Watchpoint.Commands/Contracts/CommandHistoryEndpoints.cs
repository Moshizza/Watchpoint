using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Api.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Commands.Contracts;

/// <summary>
/// <c>GET /api/v1/history/commands</c> (spec HIS §7, CMD §11): the commands of a time range, also those the 24 h cache of
/// <c>GET /api/v1/commands</c> has forgotten, for the same readers.
/// </summary>
internal static class CommandHistoryEndpoints
{
    /// <summary>The most values of a list filter.</summary>
    private const int MaxValues = 100;

    public static void Map(IEndpointRouteBuilder endpoints) =>
        endpoints.MapGet("/api/v1/history/commands", ListAsync).RequireAuthentication().WithPaging().Heavy().WithTags("History")
            .WithName("History_Commands").WithSummary("Commands of a time range");

    /// <summary>A command in history: the fields of <see cref="CommandsEndpoints.CommandDto"/> that history keeps, and the device name at the time.</summary>
    internal sealed record HistoryCommandDto(
        Guid Id, Guid? GroupId, Guid DeviceId, string? DeviceName, string Command, JsonElement Arguments, JsonElement Issuer, string? Reason, Risk? EffectiveRisk,
        CommandPriority? Priority, CommandState State, DateTimeOffset RequestedAt, DateTimeOffset? QueuedAt, DateTimeOffset? DispatchedAt,
        DateTimeOffset? CompletedAt, DateTimeOffset? VerifiedAt, int Attempt, Guid? ApprovedBy, string? ApprovedByName, CommandsEndpoints.FailureDto? Failure, RejectionDto? Rejection,
        string? IssuerUserName);

    /// <summary>Why a command was rejected.</summary>
    internal sealed record RejectionDto(string Code, IReadOnlyDictionary<string, string?> Args);

    private static async Task<IResult> ListAsync(HttpContext http, [FromServices] IHistoryQueries history, [FromServices] IUserNames names, [FromServices] TimeProvider time, CancellationToken ct)
    {
        if (!http.Paging().TryGetValue(out var paging, out var error)
            || !Bind(http.Request.Query, time.GetUtcNow(), out var mine).TryGetValue(out var query, out error))
        {
            return HttpResults.Problem(error);
        }

        // As GET /commands: the caller's own, and with commands.viewAll those of others within its scope.
        var user = http.CurrentUser();
        var viewAll = PermissionCode.FromTrusted(CommandsEndpoints.ViewAllPermission);
        query = query with { Reader = user.UserId };
        if (!mine && await user.HasPermissionAsync(viewAll, ct).ConfigureAwait(false))
        {
            var scope = await user.GetVisibleScopeAsync(viewAll, ct).ConfigureAwait(false);
            query = query with { Scope = scope.IsEverything ? null : new HistoryScope(null, [.. scope.Devices ?? new HashSet<DeviceId>()]), OwnUser = user.UserId };
        }
        else
        {
            query = query with { IssuerUser = user.UserId };
        }

        var page = await history.QueryCommandsAsync(query, paging.Page, ct).ConfigureAwait(false);
        return HttpResults.From(page, p => ApiResults.Page([.. p.Items.Select(r => ToDto(r, names))], p.NextCursor));
    }

    /// <summary>Binds <c>from</c>, <c>to</c>, <c>device</c>, <c>state</c>, <c>path</c> and <c>location</c>; <c>mine</c> is returned apart (the endpoint sets the issuer).</summary>
    internal static Result<CommandHistoryQuery> Bind(IQueryCollection parameters, DateTimeOffset now, out bool mine)
    {
        var q = new QueryReader(parameters);
        var from = q.RequiredTime("from");
        var to = q.RequiredTime("to");
        var devices = q.Many("device", "uuid", MaxValues, t => QueryReader.Uuid(t) is { } id ? DeviceId.From(id) : (DeviceId?)null);
        var states = q.Many("state", "commandState", MaxValues, QueryReader.Name<CommandHistoryState>);
        var locations = q.Many("location", "uuid", MaxValues, t => QueryReader.Uuid(t) is { } id ? LocationId.From(id) : (LocationId?)null);
        var path = q.One("path", "commandPath", t => CommandPath.Parse(t).TryGetValue(out var parsed, out _) ? parsed : (CommandPath?)null);
        mine = q.Flag("mine") == true;
        if (q.Errors.Count > 0)
        {
            return CommonErrors.ValidationFailed(q.Errors);
        }

        return HistoryRange.Check(from, to, now, devices is not null) is { } range
            ? range
            : new CommandHistoryQuery(from, to, devices, States: states, Path: path?.Value, LocationsSubtree: locations);
    }

    internal static HistoryCommandDto ToDto(CommandHistoryRow r, IUserNames names)
    {
        var approvedBy = ApprovedBy(r);

        // A record of failure has a category; one of rejection has the code of the error.
        var failed = r.Failure is { ValueKind: JsonValueKind.Object } f && f.TryGetProperty("category", out _);
        return new HistoryCommandDto(
            r.Id, r.GroupId, r.DeviceId, r.DeviceName, r.Path, r.Arguments, r.Issuer, r.Reason, r.Risk < 0 ? null : (Risk)r.Risk,
            r.Priority < 0 ? null : (CommandPriority)r.Priority, Enum.Parse<CommandState>(r.State.ToString()), r.RequestedAt, r.QueuedAt, r.DispatchedAt,
            r.CompletedAt, r.VerifiedAt, r.Attempt, approvedBy, Name(approvedBy),
            failed ? r.Failure!.Value.Deserialize<CommandsEndpoints.FailureDto>(ApiJson.Options) : null,
            failed || r.Failure is null ? null : r.Failure.Value.Deserialize<RejectionDto>(ApiJson.Options),
            Name(r.IssuerUser));

        string? Name(Guid? user) => names.NameOf(user is { } id ? UserId.From(id) : null);
    }

    private static Guid? ApprovedBy(CommandHistoryRow r) =>
        r.State != CommandHistoryState.Rejected && r.Approval is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty("by", out var by) && by.TryGetGuid(out var id) ? id : null;
}
