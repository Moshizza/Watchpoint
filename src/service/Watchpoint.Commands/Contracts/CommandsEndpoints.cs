using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Primitives;
using Watchpoint.Api.Contracts;
using Watchpoint.Commands.Internal.Groups;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Commands.Contracts;

/// <summary>The HTTP endpoints of the commands (spec CMD §11).</summary>
public static class CommandsEndpoints
{
    /// <summary>See every command (scope: devices), not only one's own.</summary>
    public const string ViewAllPermission = "commands.viewAll";

    /// <summary>Cancel commands issued by others (scope: devices).</summary>
    public const string CancelAnyPermission = "commands.cancelAny";

    /// <summary>The most states a list filter may name.</summary>
    private const int MaxStates = 16;

    /// <summary>The arguments of a request without any: an empty object (recorded as such in group records).</summary>
    private static readonly JsonElement _noArguments = JsonDocument.Parse("{}").RootElement.Clone();

    /// <summary>Maps the endpoints.</summary>
    /// <param name="endpoints">The route builder.</param>
    /// <returns>The same builder.</returns>
    public static IEndpointRouteBuilder MapCommandsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var g = endpoints.MapGroup("/api/v1/commands").WithTags("Commands");
        g.MapPost("/", RequestAsync).RequireAuthentication().Produces<AcceptedDto>(StatusCodes.Status202Accepted).WithName("Commands_Request").WithSummary("Request a command (one device, several devices or a selector)");
        g.MapGet("/", List).RequireAuthentication().WithPaging().OperationRead().Produces<PageDto<CommandDto>>().WithName("Commands_List").WithSummary("Recent commands (24 h)");
        g.MapGet("/{id:guid}", GetAsync).RequireAuthentication().OperationRead().Produces<CommandDto>().WithName("Commands_Get").WithSummary("One command with its lifecycle")
            .WithDescription("404 is no proof that nothing was sent: another node may have accepted the command and this one has not read it yet, or it finished before this node started (then it is in the history). To ask again, send the same clientCommandId.");
        g.MapPost("/{id:guid}/cancel", CancelAsync).RequireAuthentication().Repeatable().Produces(StatusCodes.Status204NoContent).WithName("Commands_Cancel").WithSummary("Cancel a queued or awaiting command");
        g.MapPost("/{id:guid}/approve", ApproveAsync).RequireAuthentication().Repeatable().Produces(StatusCodes.Status204NoContent).WithName("Commands_Approve").WithSummary("Approve a command awaiting approval");
        g.MapPost("/{id:guid}/reject", RejectAsync).RequireAuthentication().Repeatable().Produces(StatusCodes.Status204NoContent).WithName("Commands_Reject").WithSummary("Refuse a command awaiting approval");
        endpoints.MapGet("/api/v1/devices/{id:guid}/commands", Available).RequireAuthentication().WithTags("Commands")
            .OperationRead().Produces<IReadOnlyList<AvailableDto>>().WithName("Commands_Available").WithSummary("The commands of a device the caller may run");
        var groups = endpoints.MapGroup("/api/v1/command-groups").WithTags("Commands");
        groups.MapGet("/{id:guid}", GetGroupAsync).RequireAuthentication().OperationRead().Produces<GroupDto>().WithName("Commands_GetGroup").WithSummary("A group with its counters and children");
        groups.MapPost("/{id:guid}/retry", RetryAsync).RequireAuthentication().Produces<AcceptedDto>(StatusCodes.Status202Accepted).WithName("Commands_RetryGroup").WithSummary("Retry the failed children of a group");
        CommandHistoryEndpoints.Map(endpoints);
        return endpoints;
    }

    /// <summary>The body of <c>POST /api/v1/commands</c>.</summary>
    internal sealed record RequestBody(
        TargetBody? Target, string? Command, JsonElement? Arguments, string? Reason, string? StepUpToken, string? ClientCommandId,
        CommandPriority? Priority, DateTimeOffset? NotBefore, TimeSpan? Timeout);

    /// <summary>One of <c>deviceId</c>, <c>deviceIds</c> or <c>selector</c> (the filters of <c>GET /api/v1/devices</c>).</summary>
    internal sealed record TargetBody(Guid? DeviceId, IReadOnlyList<Guid>? DeviceIds, JsonElement? Selector);

    /// <summary>The body of <c>reject</c>.</summary>
    internal sealed record ReasonBody(string? Reason);

    /// <summary>The body of <c>retry</c>.</summary>
    internal sealed record RetryBody(string? Reason, string? StepUpToken);

    /// <summary>The answer of an accepted request.</summary>
    internal sealed record AcceptedDto(Guid Id, bool IsGroup, CommandState State, int TargetCount);

    /// <summary>A command with its lifecycle (the API and live form of <see cref="Command"/>).</summary>
    internal sealed record CommandDto(
        Guid Id, string? ClientCommandId, Guid? GroupId, Guid DeviceId, string Command, IReadOnlyDictionary<string, WpValue> Arguments,
        CommandIssuer Issuer, string? Reason, Risk EffectiveRisk, CommandPriority Priority, TimeSpan Timeout, DateTimeOffset? NotBefore,
        DateTimeOffset ExpiresAt, ApprovalDto? Approval, CommandState State, DateTimeOffset RequestedAt, DateTimeOffset? QueuedAt,
        DateTimeOffset? DispatchedAt, DateTimeOffset? CompletedAt, DateTimeOffset? VerifiedAt, int Attempt, FailureDto? Failure,
        string? IssuerUserName);

    /// <summary>The approval of a four-eyes command.</summary>
    internal sealed record ApprovalDto(Guid? ApprovedBy, string? ApprovedByName, DateTimeOffset? ApprovedAt, DateTimeOffset RequestExpiresAt);

    /// <summary>Why a command did not succeed.</summary>
    internal sealed record FailureDto(FailureCategory Category, string MessageKey, IReadOnlyDictionary<string, string?> Args, string? VendorCode);

    /// <summary>A command a caller may run on a device.</summary>
    internal sealed record AvailableDto(string Command, JsonElement Parameters, Risk EffectiveRisk, bool RequiresReason, bool RequiresStepUp,
        bool RequiresApproval, bool Batchable, IReadOnlyList<ArgumentRequirement> ByArgument)
    {
        public static AvailableDto Of(AvailableCommand a) =>
            new(a.Path.Value, a.Parameters.RawElement, a.EffectiveRisk, a.RequiresReason, a.RequiresStepUp, a.RequiresApproval, a.Batchable, a.ByArgument);
    }

    /// <summary>A group with its counters and children.</summary>
    internal sealed record GroupDto(Guid Id, string Command, CommandIssuer Issuer, DateTimeOffset RequestedAt, CommandGroupCounters Counters,
        IReadOnlyList<GroupChildDto> Children, Guid? RetryOf, DateTimeOffset? CompletedAt, string? IssuerUserName);

    /// <summary>A child of a group.</summary>
    internal sealed record GroupChildDto(Guid DeviceId, Guid? CommandId, CommandState State);

    internal static CommandDto ToDto(Command c, IUserNames names) => new(
        c.Id.Value, c.ClientCommandId, c.GroupId?.Value, c.Target.Value, c.Path.Value, c.Arguments, c.Issuer, c.Reason, c.EffectiveRisk, c.Priority,
        c.Timeout, c.NotBefore, c.ExpiresAt,
        c.Approval is { } a ? new ApprovalDto(a.ApprovedBy?.Value, names.NameOf(a.ApprovedBy), a.ApprovedAt, a.RequestExpiresAt) : null,
        c.State, c.RequestedAt, c.QueuedAt, c.DispatchedAt, c.CompletedAt, c.VerifiedAt, c.Attempt,
        c.Failure is { } f ? new FailureDto(f.Category, f.MessageKey, f.Args, f.VendorCode) : null,
        names.NameOf(c.Issuer.Identity));

    internal static GroupDto ToDto(CommandGroup g, IUserNames names) => new(
        g.Id.Value, g.Path.Value, g.Issuer, g.RequestedAt, g.Counters,
        [.. g.Children.Select(c => new GroupChildDto(c.Target.Value, c.CommandId?.Value, c.State))], g.RetryOf?.Value, g.CompletedAt,
        names.NameOf(g.Issuer.Identity));

    /// <summary>The issuer of a request made through the API: the current user and session.</summary>
    internal static CommandIssuer.User IssuerOf(ICurrentUser user) => new(user.UserId, user.SessionId, user.ClientKind, null);

    /// <summary>
    /// Whether <paramref name="user"/> may read <paramref name="command"/>: its issuer, a user holding
    /// <c>commands.viewAll</c> on its device, or a user who may approve it.
    /// </summary>
    internal static async ValueTask<bool> CanViewAsync(ICurrentUser user, Command command, ICommandAuthorizer authorizer, TimeProvider time, CancellationToken ct)
    {
        if (command.Issuer.Identity == user.UserId || await SeesAsync(user, command.Target, ViewAllPermission, ct).ConfigureAwait(false))
        {
            return true;
        }

        return authorizer.CanApprove(user.UserId, command, time.GetUtcNow());
    }

    /// <summary>Whether <paramref name="user"/> holds <paramref name="permission"/> on <paramref name="device"/>.</summary>
    internal static async ValueTask<bool> SeesAsync(ICurrentUser user, DeviceId device, string permission, CancellationToken ct)
    {
        var code = PermissionCode.FromTrusted(permission);
        if (!await user.HasPermissionAsync(code, ct).ConfigureAwait(false))
        {
            return false;
        }

        var scope = await user.GetVisibleScopeAsync(code, ct).ConfigureAwait(false);
        return scope.IsEverything || scope.Devices?.Contains(device) == true;
    }

    /// <summary>
    /// The devices <paramref name="user"/> may count in a group of <paramref name="issuer"/> (spec CMD §11):
    /// <see langword="null"/> for all of them (their own group, or <c>commands.viewAll</c> everywhere), else the devices
    /// <c>commands.viewAll</c> covers, as for the children in the command list.
    /// </summary>
    internal static async ValueTask<IReadOnlySet<DeviceId>?> GroupDevicesAsync(ICurrentUser user, UserId issuer, CancellationToken ct)
    {
        if (issuer == user.UserId)
        {
            return null;
        }

        var viewAll = PermissionCode.FromTrusted(ViewAllPermission);
        if (!await user.HasPermissionAsync(viewAll, ct).ConfigureAwait(false))
        {
            return FrozenSet<DeviceId>.Empty;
        }

        var scope = await user.GetVisibleScopeAsync(viewAll, ct).ConfigureAwait(false);
        return scope.IsEverything ? null : scope.Devices ?? FrozenSet<DeviceId>.Empty;
    }

    private static async Task<IResult> RequestAsync(RequestBody? body, HttpContext http, [FromServices] ICommandService commands, CancellationToken ct)
    {
        var user = http.CurrentUser();
        var bound = await BindAsync(body, user, ct).ConfigureAwait(false);
        if (!bound.TryGetValue(out var request, out var error))
        {
            return HttpResults.Problem(error);
        }

        var accepted = await commands.RequestAsync(request, ct).ConfigureAwait(false);
        return HttpResults.From(accepted, a => Results.Json(new AcceptedDto(a.Id.Value, a.IsGroup, a.State, a.TargetCount), ApiJson.Options,
            statusCode: StatusCodes.Status202Accepted));
    }

    private static async Task<Result<CommandRequest>> BindAsync(RequestBody? body, ICurrentUser user, CancellationToken ct)
    {
        if (body is null)
        {
            return CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/target"), CommonErrors.RequiredAt("/command")]);
        }

        List<FieldError> errors = [];
        CommandPath? path = null;
        if (string.IsNullOrEmpty(body.Command))
        {
            errors.Add(CommonErrors.RequiredAt("/command"));
        }
        else if (CommandPath.Parse(body.Command).TryGetValue(out var parsed, out _))
        {
            path = parsed;
        }
        else
        {
            errors.Add(CommonErrors.InvalidFormatAt("/command", "commandPath"));
        }

        var target = await TargetAsync(body.Target, user, errors, ct).ConfigureAwait(false);
        if (body.Arguments is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined) })
        {
            errors.Add(CommonErrors.InvalidFormatAt("/arguments", "object"));
        }

        if (errors.Count > 0 || target is null || path is not { } command)
        {
            return CommonErrors.ValidationFailed(errors);
        }

        var arguments = body.Arguments is { ValueKind: JsonValueKind.Object } a ? a.Clone() : _noArguments;
        return new CommandRequest(target, command, arguments, IssuerOf(user), body.Reason, body.StepUpToken, body.ClientCommandId,
            body.Priority, body.NotBefore, body.Timeout, Correlation: null);
    }

    private static async Task<CommandTargetSpec?> TargetAsync(TargetBody? body, ICurrentUser user, List<FieldError> errors, CancellationToken ct)
    {
        var given = (body?.DeviceId is null ? 0 : 1) + (body?.DeviceIds is null ? 0 : 1) + (body?.Selector is null ? 0 : 1);
        if (body is null || given != 1)
        {
            errors.Add(given == 0 ? CommonErrors.RequiredAt("/target") : CommonErrors.InvalidFormatAt("/target", "oneOf"));
            return null;
        }

        if (body.DeviceId is { } one)
        {
            return new CommandTargetSpec.Device(DeviceId.From(one));
        }

        if (body.DeviceIds is { } many)
        {
            return new CommandTargetSpec.Devices([.. many.Select(DeviceId.From)]);
        }

        if (body.Selector is not { ValueKind: JsonValueKind.Object } selector)
        {
            errors.Add(CommonErrors.InvalidFormatAt("/target/selector", "object"));
            return null;
        }

        // The selector takes the filters of GET /api/v1/devices; the selection is limited by the authorizer (CMD §10).
        var scope = await user.GetVisibleScopeAsync(PermissionCode.FromTrusted(RegistryEndpoints.ViewPermission), ct).ConfigureAwait(false);
        if (!RegistryEndpoints.BindDeviceQuery(ToQuery(selector), scope).TryGetValue(out var query, out var error))
        {
            errors.AddRange((error.FieldErrors ?? []).Select(f => FieldError.Create(f.Path.Replace("/query/", "/target/selector/", StringComparison.Ordinal), f.Code)));
            return null;
        }

        return new CommandTargetSpec.Selector(query);
    }

    private static QueryCollection ToQuery(JsonElement filters)
    {
        var values = new Dictionary<string, StringValues>(StringComparer.Ordinal);
        foreach (var property in filters.EnumerateObject())
        {
            values[property.Name] = property.Value.ValueKind == JsonValueKind.Array
                ? new StringValues([.. property.Value.EnumerateArray().Select(Text)])
                : Text(property.Value);
        }

        return new QueryCollection(values);

        static string Text(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.String => e.GetString() ?? string.Empty,
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => e.GetRawText(),
        };
    }

    private static async Task<IResult> GetAsync(Guid id, HttpContext http, [FromServices] ICommandService commands, [FromServices] ICommandAuthorizer authorizer,
        [FromServices] TimeProvider time, [FromServices] IUserNames names, CancellationToken ct)
    {
        var commandId = CommandId.From(id);
        if (!commands.Get(commandId).TryGetValue(out var command, out var error))
        {
            return HttpResults.Problem(error);
        }

        // Not readable by the caller: as if it did not exist.
        return await CanViewAsync(http.CurrentUser(), command, authorizer, time, ct).ConfigureAwait(false)
            ? ApiResults.Ok(ToDto(command, names))
            : HttpResults.Problem(CommandErrors.CommandNotFound(commandId));
    }

    private static async Task<IResult> List(HttpContext http, [FromServices] ICommandService commands, [FromServices] IUserNames names, CancellationToken ct)
    {
        var paging = http.Paging();
        if (!paging.TryGetValue(out var p, out var pagingError))
        {
            return HttpResults.Problem(pagingError);
        }

        var bound = BindList(http.Request.Query, out var mine);
        if (!bound.TryGetValue(out var query, out var error))
        {
            return HttpResults.Problem(error);
        }

        // The caller's own, to any device, and with commands.viewAll those of others within its scope.
        var user = http.CurrentUser();
        var viewAll = PermissionCode.FromTrusted(ViewAllPermission);
        if (!mine && await user.HasPermissionAsync(viewAll, ct).ConfigureAwait(false))
        {
            var scope = await user.GetVisibleScopeAsync(viewAll, ct).ConfigureAwait(false);
            query = query with { Within = scope.IsEverything ? null : scope.Devices ?? new HashSet<DeviceId>(), Own = user.UserId };
        }
        else
        {
            query = query with { Issuer = user.UserId };
        }

        var page = commands.List(query, p.Page);
        return HttpResults.From(page, x => ApiResults.Page([.. x.Items.Select(c => ToDto(c, names))], x.NextCursor));
    }

    /// <summary>Binds <c>device</c>, <c>state</c> (repeated or comma-separated), <c>from</c>, <c>to</c>, <c>group</c>; <c>mine</c> is returned apart (the endpoint sets the issuer).</summary>
    internal static Result<CommandListQuery> BindList(IQueryCollection q, out bool mine)
    {
        List<FieldError> errors = [];
        Guid? GuidOf(string name)
        {
            if (!q.TryGetValue(name, out var v) || StringValues.IsNullOrEmpty(v))
            {
                return null;
            }

            if (Guid.TryParse(v, out var g))
            {
                return g;
            }

            errors.Add(CommonErrors.InvalidFormatAt("/query/" + name, "uuid"));
            return null;
        }

        DateTimeOffset? TimeOf(string name)
        {
            if (!q.TryGetValue(name, out var v) || StringValues.IsNullOrEmpty(v))
            {
                return null;
            }

            if (DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t))
            {
                return t;
            }

            errors.Add(CommonErrors.InvalidFormatAt("/query/" + name, "date-time"));
            return null;
        }

        mine = false;
        if (q.TryGetValue("mine", out var mineText) && !StringValues.IsNullOrEmpty(mineText))
        {
            if (!bool.TryParse(mineText, out mine))
            {
                errors.Add(CommonErrors.InvalidFormatAt("/query/mine", "boolean"));
            }
        }

        HashSet<CommandState>? states = null;
        foreach (var text in q["state"].SelectMany(v => (v ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            if (Enum.TryParse<CommandState>(text, ignoreCase: true, out var state) && Enum.IsDefined(state) && !int.TryParse(text, out _))
            {
                (states ??= []).Add(state);
            }
            else
            {
                errors.Add(CommonErrors.InvalidFormatAt("/query/state", "commandState"));
            }
        }

        if (states is { Count: > MaxStates })
        {
            errors.Add(CommonErrors.TooLongAt("/query/state", MaxStates));
        }

        var device = GuidOf("device");
        var group = GuidOf("group");
        var from = TimeOf("from");
        var to = TimeOf("to");
        if (errors.Count > 0)
        {
            return CommonErrors.ValidationFailed(errors);
        }

        return new CommandListQuery(
            Device: device is { } d ? DeviceId.From(d) : null,
            States: states,
            From: from,
            To: to,
            Group: group is { } g ? CommandId.From(g) : null);
    }

    private static async Task<IResult> CancelAsync(Guid id, HttpContext http, [FromServices] ICommandService commands, CancellationToken ct)
    {
        var commandId = CommandId.From(id);
        var user = http.CurrentUser();
        if (!commands.Get(commandId).TryGetValue(out var command, out var error))
        {
            return HttpResults.Problem(error);
        }

        if (command.Issuer.Identity != user.UserId && !await SeesAsync(user, command.Target, CancelAnyPermission, ct).ConfigureAwait(false))
        {
            return HttpResults.Problem(CommonErrors.Forbidden(PermissionCode.FromTrusted(CancelAnyPermission)));
        }

        var result = await commands.CancelAsync(commandId, IssuerOf(user), ct, http.OperationId()).ConfigureAwait(false);
        return HttpResults.From(result, () => Results.NoContent());
    }

    private static async Task<IResult> ApproveAsync(Guid id, HttpContext http, [FromServices] ICommandService commands, CancellationToken ct)
    {
        var user = http.CurrentUser();
        var result = await commands.ApproveAsync(CommandId.From(id), user.UserId, user.SessionId, ct, http.OperationId()).ConfigureAwait(false);
        return HttpResults.From(result, () => Results.NoContent());
    }

    private static async Task<IResult> RejectAsync(Guid id, ReasonBody? body, HttpContext http, [FromServices] ICommandService commands, CancellationToken ct)
    {
        var user = http.CurrentUser();
        var result = await commands.RejectAsync(CommandId.From(id), user.UserId, body?.Reason ?? string.Empty, ct, http.OperationId()).ConfigureAwait(false);
        return HttpResults.From(result, () => Results.NoContent());
    }

    private static IResult Available(Guid id, HttpContext http, [FromServices] ICommandService commands) =>
        ApiResults.Ok(commands.GetAvailable(DeviceId.From(id), IssuerOf(http.CurrentUser()))
            .Select(AvailableDto.Of)
            .ToList());

    internal static async Task<IResult> GetGroupAsync(Guid id, HttpContext http, [FromServices] GroupCommandCoordinator groups, [FromServices] IUserNames names, CancellationToken ct)
    {
        var groupId = CommandId.From(id);
        if (groups.Find(groupId) is not { } found)
        {
            return HttpResults.Problem(CommandErrors.CommandNotFound(groupId));
        }

        var visible = await GroupDevicesAsync(http.CurrentUser(), found.Request.Issuer.Identity, ct).ConfigureAwait(false);

        // None of its devices readable by the caller: as if it did not exist.
        return groups.View(groupId, visible) is { } group
            ? ApiResults.Ok(ToDto(group, names))
            : HttpResults.Problem(CommandErrors.CommandNotFound(groupId));
    }

    private static async Task<IResult> RetryAsync(Guid id, RetryBody? body, HttpContext http, [FromServices] ICommandService commands, CancellationToken ct)
    {
        var groupId = CommandId.From(id);
        var user = http.CurrentUser();
        if (!commands.GetGroup(groupId).TryGetValue(out var group, out var error))
        {
            return HttpResults.Problem(error);
        }

        if (group.Issuer.Identity != user.UserId)
        {
            return HttpResults.Problem(CommandErrors.CommandNotFound(groupId));
        }

        var accepted = await commands.RetryFailedAsync(groupId, IssuerOf(user), body?.Reason, body?.StepUpToken, ct).ConfigureAwait(false);
        return HttpResults.From(accepted, a => Results.Json(new AcceptedDto(a.Id.Value, a.IsGroup, a.State, a.TargetCount), ApiJson.Options,
            statusCode: StatusCodes.Status202Accepted));
    }
}
