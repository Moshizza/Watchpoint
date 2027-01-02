using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Api.Contracts;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integrations.Internal.Context;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Integrations.Contracts;

/// <summary>
/// The connection endpoints (spec IRT §10) on the API framework (permission filter, desktop-only changes, If-Match,
/// discovery as a job) and the connectors' inbound HTTP route.
/// </summary>
public static class ConnectionEndpoints
{
    /// <summary>Maps <c>/api/v1/connections</c> and <c>/integrations/{connectionId}/{**path}</c>.</summary>
    /// <param name="endpoints">The route builder.</param>
    /// <returns><paramref name="endpoints"/>.</returns>
    public static IEndpointRouteBuilder MapConnectionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        // Inbound connector routes: authenticated by the connector's declared scheme before its handler runs.
        endpoints.Map(InboundRouter.RoutePrefix + "/{connectionId:guid}/{**path}", (HttpContext http, Guid connectionId, string? path, InboundRouter router) =>
            router.HandleAsync(http, connectionId, path))
            .WithMetadata(new UnauthenticatedBodyLimit(InboundRouter.MaxBodyBytes));

        var group = endpoints.MapGroup("/api/v1/connections").WithTags("Connections");
        var view = group.MapGroup(string.Empty).RequirePermission(ViewPermission);
        view.MapGet(string.Empty, (IConnectionManager manager) => ApiResults.Page([.. manager.List().Select(c => ConnectionDto.Of(c, manager.GetStatus(c.Id)))], null))
            .Produces<PageDto<ConnectionDto>>().WithName("Connections_ListConnections").WithSummary("Connections with status");
        view.MapGet("{id:guid}", (Guid id, IConnectionManager manager) =>
            manager.Get(ConnectionId.From(id)).TryGetValue(out var connection, out var error)
                ? ApiResults.Ok(ConnectionDto.Of(connection, manager.GetStatus(connection.Id)))
                : EndpointResults.Problem(error)).Produces<ConnectionDto>().WithName("Connections_GetConnection").WithSummary("Connection and status");
        view.MapGet("{id:guid}/events", async (Guid id, string? from, string? to, IConnectionManager manager, TimeProvider time, CancellationToken ct) =>
        {
            var until = Time(to) ?? time.GetUtcNow().AddSeconds(1);
            var since = Time(from) ?? until.AddDays(-1);
            if (!manager.Get(ConnectionId.From(id)).IsSuccess)
            {
                return EndpointResults.Problem(IntegrationErrors.ConnectionNotFoundError(ConnectionId.From(id)));
            }

            var events = await manager.GetEventsAsync(ConnectionId.From(id), since, until, ct).ConfigureAwait(false);
            return ApiResults.Items(events.Select(ConnectionEventDto.Of));
        }).Produces<ItemsDto<ConnectionEventDto>>().WithName("Connections_ListConnectionEvents").WithSummary("Connection state timeline");

        // Changes (IRT §10): configuration permissions, desktop client only (API §5.3).
        var edit = group.MapGroup(string.Empty).RequirePermission(EditPermission).ConfigurationEndpoint();
        var operate = group.MapGroup(string.Empty).RequirePermission(OperatePermission).ConfigurationEndpoint();
        edit.MapPost(string.Empty, CreateAsync).Produces<ConnectionDto>(StatusCodes.Status201Created).WithName("Connections_CreateConnection").WithSummary("Create a connection");
        edit.MapPatch("{id:guid}", UpdateAsync).Versioned().Produces<ConnectionDto>().WithName("Connections_UpdateConnection").WithSummary("Update a connection (If-Match)");
        edit.MapDelete("{id:guid}", async (Guid id, bool? deleteDevices, IConnectionManager manager, CancellationToken ct) =>
            Done(await manager.DeleteAsync(ConnectionId.From(id), deleteDevices ?? false, Context(), ct).ConfigureAwait(false), StatusCodes.Status204NoContent))
            .Produces(StatusCodes.Status204NoContent).WithName("Connections_DeleteConnection").WithSummary("Delete a connection, with its servers and devices when it has any");
        group.MapGroup(string.Empty).RequirePermission(EditPermission).MapGet("{id:guid}/deletion", GetDeletionAsync)
            .Produces<ConnectionDeletionDto>().WithName("Connections_GetConnectionDeletion").WithSummary("What goes with the connection, and what uses it");
        operate.MapPost("{id:guid}/start", async (Guid id, HttpContext http, IConnectionManager manager, CancellationToken ct) =>
            Status(manager, id, await manager.StartAsync(ConnectionId.From(id), Context(http), ct).ConfigureAwait(false))).Produces<ConnectionDto>().WithName("Connections_StartConnection");
        operate.MapPost("{id:guid}/stop", async (Guid id, HttpContext http, IConnectionManager manager, CancellationToken ct) =>
            Status(manager, id, await manager.StopAsync(ConnectionId.From(id), Context(http), ct).ConfigureAwait(false))).Produces<ConnectionDto>().WithName("Connections_StopConnection");
        operate.MapPost("{id:guid}/restart", async (Guid id, HttpContext http, IConnectionManager manager, CancellationToken ct) =>
            Status(manager, id, await manager.RestartAsync(ConnectionId.From(id), Context(http), ct).ConfigureAwait(false))).Produces<ConnectionDto>().WithName("Connections_RestartConnection");
        edit.MapPost("test", TestAsync).Produces<ConnectionTestDto>().WithName("Connections_TestConnection").WithSummary("Test unsaved settings");
        edit.MapPost("{id:guid}/upgrade/check", CheckUpgradeAsync)
            .Produces<UpgradePreviewDto>().WithName("Connections_CheckUpgrade").WithSummary("Check an upgrade to another package version without changing anything");
        // An upgrade changes settings without a publication: it needs the right to publish as well as to edit.
        var upgrade = group.MapGroup(string.Empty).RequirePermission(EditPermission).RequirePermission(PublishPermission).ConfigurationEndpoint();
        upgrade.MapPost("{id:guid}/upgrade", StartUpgradeAsync)
            .Produces<JsonElement>(StatusCodes.Status202Accepted).WithName("Connections_StartUpgrade").WithSummary("Upgrade to another package version; rolls back when it does not prove itself");
        upgrade.MapPost("{id:guid}/upgrade/cancel", async (Guid id, HttpContext http, IConnectionUpgrades upgrades, CancellationToken ct) =>
        {
            var cancelled = await upgrades.CancelUpgradeAsync(ConnectionId.From(id), new ChangeContext(http.CurrentUser().UserId, "api"), ct).ConfigureAwait(false);
            return cancelled.IsSuccess ? Results.NoContent() : EndpointResults.Problem(cancelled.Error);
        }).Produces(StatusCodes.Status204NoContent).WithName("Connections_CancelUpgrade").WithSummary("Give up the upgrade under way: the connection goes back");
        upgrade.MapPost("upgrades", CreateBatchAsync).Produces<UpgradeBatchDto>(StatusCodes.Status202Accepted).WithName("Connections_CreateUpgradeBatch").WithSummary("Upgrade several connections one after the other");
        upgrade.MapPost("upgrades/{batchId:guid}/cancel", async (Guid batchId, HttpContext http, IUpgradeBatches batches, CancellationToken ct) =>
        {
            var cancelled = await batches.CancelBatchAsync(batchId, new ChangeContext(http.CurrentUser().UserId, "api"), ct).ConfigureAwait(false);
            return cancelled.IsSuccess ? Results.NoContent() : EndpointResults.Problem(cancelled.Error);
        }).Produces(StatusCodes.Status204NoContent).WithName("Connections_CancelUpgradeBatch").WithSummary("No further connection of the batch is upgraded");
        var approve = group.MapGroup(string.Empty).RequirePermission(ApprovePermission).ConfigurationEndpoint();
        approve.MapPost("upgrades/{batchId:guid}/approve", async (Guid batchId, HttpContext http, IUpgradeBatches batches, CancellationToken ct) =>
        {
            var approved = await batches.ApproveBatchAsync(batchId, new ChangeContext(http.CurrentUser().UserId, "api"), ct).ConfigureAwait(false);
            return approved.TryGetValue(out var batch, out var error)
                ? ApiResults.Ok(UpgradeBatchDto.Of(batch))
                : EndpointResults.Problem(error);
        }).Produces<UpgradeBatchDto>().WithName("Connections_ApproveUpgradeBatch").WithSummary("Approve a requested upgrade (not one's own)");
        approve.MapPost("upgrades/{batchId:guid}/reject", async (Guid batchId, HttpContext http, IUpgradeBatches batches, CancellationToken ct) =>
        {
            using var body = await ReadAsync(http.Request, ct).ConfigureAwait(false);
            if (body is null)
            {
                return InvalidBody();
            }

            var rejected = await batches.RejectBatchAsync(batchId, String(body.RootElement, "reason"), new ChangeContext(http.CurrentUser().UserId, "api"), ct)
                .ConfigureAwait(false);
            return rejected.IsSuccess ? Results.NoContent() : EndpointResults.Problem(rejected.Error);
        }).Produces(StatusCodes.Status204NoContent).WithName("Connections_RejectUpgradeBatch").WithSummary("Refuse a requested upgrade");
        // Those who see integrations read every request; those who only approve read the waiting ones that are theirs to answer.
        group.MapGroup(string.Empty).RequireAuthentication().MapGet("upgrades", async (string? status, HttpContext http, IUpgradeBatches batches,
            IPermissionEvaluator permissions, CancellationToken ct) =>
        {
            var user = http.CurrentUser();
            var views = await permissions.HasPermissionAsync(user, PermissionCode.FromTrusted(ViewPermission), ct).ConfigureAwait(false);
            if (!views && !await permissions.HasPermissionAsync(user, PermissionCode.FromTrusted(ApprovePermission), ct).ConfigureAwait(false))
            {
                return EndpointResults.Problem(Error.Forbidden("common.forbidden"));
            }

            UpgradeBatchStatus? wanted = null;
            if (status is not null)
            {
                if (!Enum.TryParse<UpgradeBatchStatus>(status, ignoreCase: true, out var parsed))
                {
                    return EndpointResults.Problem(CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt("/status", "status")]));
                }

                wanted = parsed;
            }

            var found = views
                ? await batches.ListBatchesAsync(wanted, ct).ConfigureAwait(false)
                : [.. (await batches.ListApprovableAsync(user.UserId, ct).ConfigureAwait(false)).Where(b => wanted is null || b.Status == wanted)];
            return ApiResults.Page([.. found.Select(UpgradeBatchDto.Of)], null);
        }).Produces<PageDto<UpgradeBatchDto>>().WithName("Connections_ListUpgradeBatches").WithSummary("Bulk upgrades and requested upgrades, newest first");
        // Readable by those who see integrations and by those who approve; what they see of each connection is checked again.
        group.MapGroup(string.Empty).RequireAuthentication().MapGet("upgrades/{batchId:guid}", GetBatchAsync)
            .Produces<UpgradeBatchDto>().WithName("Connections_GetUpgradeBatch").WithSummary("A bulk upgrade or requested upgrade, with what it would still change");
        view.MapGet("{id:guid}/upgrade", async (Guid id, IConnectionUpgrades upgrades, CancellationToken ct) =>
            await upgrades.GetUpgradeAsync(ConnectionId.From(id), ct).ConfigureAwait(false) is { } latest
                ? ApiResults.Ok(ConnectionUpgradeDto.Of(latest))
                : Results.NoContent()).Produces<ConnectionUpgradeDto>().Produces(StatusCodes.Status204NoContent).WithName("Connections_GetUpgrade").WithSummary("The newest upgrade of the connection");
        edit.MapPost("{id:guid}/discover", (Guid id, HttpContext http, IConnectionManager manager, IJobRegistry jobs) =>
        {
            var connection = ConnectionId.From(id);
            if (!manager.Get(connection).TryGetValue(out var discovering, out var error))
            {
                return EndpointResults.Problem(error);
            }

            var package = discovering.PackageId.Value;

            // API §5.6: 202 + job; the inventory is the job result.
            var job = jobs.Start("irt.discovery", http.CurrentUser().UserId, async (progress, ct) =>
            {
                progress.Report(0, DiscoveryJobProgress.RunningKey);
                var discovered = await manager.DiscoverAsync(connection, new DiscoveryJobProgress(progress, package), ct).ConfigureAwait(false);
                return discovered.TryGetValue(out var snapshot, out var failure)
                    ? Result.Success<JsonElement?>(JsonSerializer.SerializeToElement(InventoryDto.Of(snapshot), ApiJson.Options))
                    : (Result<JsonElement?>)failure;
            });
            return ApiResults.Accepted(job);
        }).AnswersJob().WithName("Connections_DiscoverConnection").WithSummary("Start a discovery job (202)");
        edit.MapPost("{id:guid}/rediscover", async (Guid id, IConnectionManager manager, CancellationToken ct) =>
        {
            var reconciled = await manager.DescribeAndReconcileAsync(ConnectionId.From(id), ct).ConfigureAwait(false);
            return reconciled.TryGetValue(out var result, out var error)
                ? ApiResults.Ok(ReconciliationDto.Of(result))
                : EndpointResults.Problem(error);
        }).Produces<ReconciliationDto>().WithName("Connections_RediscoverConnection").WithSummary("Describe and reconcile now");
        operate.MapPost("{id:guid}/protocol-trace", async (Guid id, HttpRequest request, IConnectionManager manager, CancellationToken ct) =>
        {
            using var body = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct).ConfigureAwait(false);
            if (!body.RootElement.TryGetProperty("duration", out var duration) || Duration(duration.GetString()) is not { } value)
            {
                return EndpointResults.Problem(CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt("/duration", "ISO 8601 duration")]));
            }

            return Status(manager, id, await manager.SetProtocolTraceAsync(ConnectionId.From(id), value, ct).ConfigureAwait(false));
        }).Produces<ConnectionDto>().WithName("Connections_StartProtocolTrace").WithSummary("Enable the protocol trace for a duration");

        // Reads: not limited to the desktop client as the changes above.
        var inspect = group.MapGroup(string.Empty).RequirePermission(OperatePermission);
        inspect.MapGet("{id:guid}/protocol-trace", (Guid id, HttpContext http, IConnectionManager manager) =>
        {
            if (!manager.GetProtocolTrace(ConnectionId.From(id)).TryGetValue(out var text, out var error))
            {
                return EndpointResults.Problem(error);
            }

            http.Response.Headers.CacheControl = "no-store";
            return Results.File(Encoding.UTF8.GetBytes(text), "text/plain; charset=utf-8", $"protocol-trace-{id:D}.txt");
        }).Produces(StatusCodes.Status200OK, contentType: "text/plain").WithName("Connections_DownloadProtocolTrace").WithSummary("Download the protocol trace (text, secrets masked)");
        inspect.MapGet("{id:guid}/diagnostics", GetDiagnosticsAsync)
            .Produces<DiagnosticsDto>().WithName("Connections_GetDiagnostics").WithSummary("Diagnostics of the running connector and the actions it offers");
        operate.MapPost("{id:guid}/diagnostics/{actionId}", RunDiagnosticActionAsync)
            .Produces<DiagnosticAnswerDto>().WithName("Connections_RunDiagnosticAction").WithSummary("Run a diagnostic action of the running connector");
        return endpoints;
    }

    private static async Task<IResult> CreateAsync(HttpRequest request, IConnectionManager manager, CancellationToken ct)
    {
        using var body = await ReadAsync(request, ct).ConfigureAwait(false);
        if (body is null)
        {
            return InvalidBody();
        }

        var root = body.RootElement;
        var fields = new List<FieldError>();
        var name = Name(root, fields);
        var package = PackageId.Parse(String(root, "packageId")).TryGetValue(out var p, out _) ? p : default;
        if (package == default)
        {
            fields.Add(CommonErrors.RequiredAt("/packageId"));
        }

        SemVersion? version = null;
        if (String(root, "packageVersion") is { } text && !SemVersion.TryParse(text, out version))
        {
            fields.Add(CommonErrors.InvalidFormatAt("/packageVersion", "semver"));
        }

        var location = Guid.TryParse(String(root, "locationId"), out var l) && l != Guid.Empty ? LocationId.From(l) : default;
        if (location == default)
        {
            fields.Add(CommonErrors.RequiredAt("/locationId"));
        }

        var hostMode = HostModeOf(root, fields);
        var hostId = HostIdOf(root, fields);
        if (String(root, "serverType") is not { } serverType)
        {
            fields.Add(CommonErrors.RequiredAt("/serverType"));
            serverType = string.Empty;
        }

        if (fields.Count > 0)
        {
            return EndpointResults.Problem(CommonErrors.ValidationFailed(fields));
        }

        var created = await manager.CreateAsync(new NewConnection(name!, package, version, serverType, Settings(root), Secrets(root), location,
            Bool(root, "autoImport") ?? false, Bool(root, "startNow") ?? true)
        { HostMode = hostMode, HostId = hostId }, Context(), ct).ConfigureAwait(false);
        if (!created.TryGetValue(out var id, out var error))
        {
            return EndpointResults.Problem(error);
        }

        var connection = manager.Get(id).Value;
        return EndpointResults.Json(StatusCodes.Status201Created, ConnectionDto.Of(connection, manager.GetStatus(id)), $"/api/v1/connections/{id.Value:D}");
    }

    private static async Task<IResult> GetDeletionAsync(Guid id, HttpContext http, IConnectionManager manager, [FromServices] IRegistryReader registry,
        [FromServices] IConnectionUses? uses = null, CancellationToken ct = default)
    {
        var connection = ConnectionId.From(id);
        if (!manager.Get(connection).TryGetValue(out _, out var error))
        {
            return EndpointResults.Problem(error);
        }

        var servers = registry.GetServersOfConnection(connection).Select(s => s.Id).ToList();
        var devices = servers.Count == 0 ? [] : registry.QueryDevices(new DeviceQuery(Servers: servers), new PageRequest(int.MaxValue)).Items.Select(d => d.Id).ToList();
        var found = uses is null ? new ConnectionUses(0, []) : await uses.FindAsync(servers, devices, http.CurrentUser().UserId, ct).ConfigureAwait(false);
        return ApiResults.Ok(new ConnectionDeletionDto(servers.Count, devices.Count, new ConnectionUsesDto(found.Count, found.Shown, found.Count - found.Shown.Count)));
    }

    private static async Task<IResult> UpdateAsync(Guid id, HttpRequest request, IConnectionManager manager, CancellationToken ct)
    {
        var connectionId = ConnectionId.From(id);
        if (!manager.Get(connectionId).TryGetValue(out var current, out var error))
        {
            return EndpointResults.Problem(error);
        }

        var expected = current.Version;
        if (request.Headers.IfMatch.Count > 0 && !long.TryParse(request.Headers.IfMatch[0]?.Trim('"', 'W', '/'), NumberStyles.None, CultureInfo.InvariantCulture, out expected))
        {
            return EndpointResults.Problem(CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt("If-Match", "\"<version>\"")]));
        }

        using var body = await ReadAsync(request, ct).ConfigureAwait(false);
        if (body is null)
        {
            return InvalidBody();
        }

        var root = body.RootElement;
        var fields = new List<FieldError>();
        var name = root.TryGetProperty("name", out _) ? Name(root, fields) : null;
        var hostMode = HostModeOf(root, fields);
        var hostId = HostIdOf(root, fields);
        LocationId? location = String(root, "locationId") is { } text ? Guid.TryParse(text, out var l) && l != Guid.Empty ? LocationId.From(l) : null : null;
        if (String(root, "locationId") is not null && location is null)
        {
            fields.Add(CommonErrors.InvalidFormatAt("/locationId", "uuid"));
        }

        TimeSpan? interval = null;
        if (String(root, "describeInterval") is { } d && (interval = Duration(d)) is null)
        {
            fields.Add(CommonErrors.InvalidFormatAt("/describeInterval", "ISO 8601 duration"));
        }

        if (fields.Count > 0)
        {
            return EndpointResults.Problem(CommonErrors.ValidationFailed(fields));
        }

        var update = new ConnectionUpdate(name, root.TryGetProperty("settings", out _) ? Settings(root) : null,
            root.TryGetProperty("secrets", out _) ? Secrets(root) : null, location, Bool(root, "enabled"), Bool(root, "autoImport"), hostMode, interval)
        {
            HostId = hostId,
        };
        var updated = await manager.UpdateAsync(connectionId, update, expected, Context(request.HttpContext), ct).ConfigureAwait(false);
        return Status(manager, id, updated);
    }

    private static async Task<IResult> CheckUpgradeAsync(Guid id, HttpRequest request, IConnectionUpgrades upgrades, CancellationToken ct)
    {
        using var body = await ReadAsync(request, ct).ConfigureAwait(false);
        if (body is null)
        {
            return InvalidBody();
        }

        var root = body.RootElement;
        if (!SemVersion.TryParse(String(root, "toVersion"), out var version))
        {
            return EndpointResults.Problem(CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt("/toVersion", "semver")]));
        }

        return upgrades.Check(ConnectionId.From(id), version, Secrets(root)).TryGetValue(out var preview, out var error)
            ? ApiResults.Ok(new UpgradePreviewDto(preview.FromVersion.ToString(), preview.ToVersion.ToString(), preview.Settings))
            : EndpointResults.Problem(error);
    }

    private static async Task<IResult> GetBatchAsync(Guid batchId, HttpContext http, IUpgradeBatches batches, IPermissionEvaluator permissions, CancellationToken ct)
    {
        var user = http.CurrentUser();
        if (!await permissions.HasPermissionAsync(user, PermissionCode.FromTrusted(ViewPermission), ct).ConfigureAwait(false)
            && !await permissions.HasPermissionAsync(user, PermissionCode.FromTrusted(ApprovePermission), ct).ConfigureAwait(false))
        {
            return EndpointResults.Problem(Error.Forbidden("common.forbidden"));
        }

        if (await batches.GetBatchAsync(batchId, ct).ConfigureAwait(false) is not { } batch)
        {
            return EndpointResults.Problem(Error.NotFound(IntegrationErrors.UpgradeBatchNotFound, ("batch", batchId.ToString("D"))));
        }

        var changes = await batches.GetChangesAsync(batchId, user.UserId, ct).ConfigureAwait(false);
        var requestedByName = http.RequestServices.GetService<IUpgradePolicy>()?.NameOf(batch.RequestedBy);
        return ApiResults.Ok(UpgradeBatchDto.Of(batch, changes, requestedByName));
    }

    private static async Task<IResult> CreateBatchAsync(HttpContext http, IUpgradeBatches batches, CancellationToken ct)
    {
        using var body = await ReadAsync(http.Request, ct).ConfigureAwait(false);
        if (body is null)
        {
            return InvalidBody();
        }

        var root = body.RootElement;
        var fields = new List<FieldError>();
        if (!SemVersion.TryParse(String(root, "toVersion"), out var version))
        {
            fields.Add(CommonErrors.InvalidFormatAt("/toVersion", "semver"));
        }

        var ids = new List<ConnectionId>();
        if (root.TryGetProperty("connectionIds", out var given) && given.ValueKind == JsonValueKind.Array
            && given.EnumerateArray().All(e => e.ValueKind == JsonValueKind.String && Guid.TryParse(e.GetString(), out var g) && g != Guid.Empty))
        {
            ids.AddRange(given.EnumerateArray().Select(e => ConnectionId.From(Guid.Parse(e.GetString()!))));
        }
        else
        {
            fields.Add(CommonErrors.RequiredAt("/connectionIds"));
        }

        if (fields.Count > 0)
        {
            return EndpointResults.Problem(CommonErrors.ValidationFailed(fields));
        }

        ConnectionId? canary = Guid.TryParse(String(root, "canaryId"), out var c) && c != Guid.Empty ? ConnectionId.From(c) : null;
        var created = await batches.CreateBatchAsync(version!, ids, canary, Secrets(root), new ChangeContext(http.CurrentUser().UserId, "api"), ct).ConfigureAwait(false);
        return created.TryGetValue(out var batch, out var error)
            ? Accepted(batch)
            : EndpointResults.Problem(error);
    }

    private static IResult Accepted(UpgradeBatch batch) =>
        EndpointResults.Json(StatusCodes.Status202Accepted, UpgradeBatchDto.Of(batch), $"/api/v1/connections/upgrades/{batch.Id:D}");

    private static async Task<IResult> StartUpgradeAsync(Guid id, HttpContext http, IConnectionUpgrades upgrades, IUpgradeBatches batches,
        CancellationToken ct)
    {
        using var body = await ReadAsync(http.Request, ct).ConfigureAwait(false);
        if (body is null)
        {
            return InvalidBody();
        }

        var root = body.RootElement;
        if (!SemVersion.TryParse(String(root, "toVersion"), out var version))
        {
            return EndpointResults.Problem(CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt("/toVersion", "semver")]));
        }

        var context = new ChangeContext(http.CurrentUser().UserId, "api");
        if (http.RequestServices.GetService<IUpgradePolicy>() is { RequiresApproval: true })
        {
            var requested = await batches.CreateBatchAsync(version, [ConnectionId.From(id)], null, Secrets(root), context, ct).ConfigureAwait(false);
            return requested.TryGetValue(out var batch, out var refused) ? Accepted(batch) : EndpointResults.Problem(refused);
        }

        var started = await upgrades.StartUpgradeAsync(ConnectionId.From(id), version, Secrets(root), context, ct).ConfigureAwait(false);
        return started.TryGetValue(out var upgrade, out var error)
            ? EndpointResults.Json(StatusCodes.Status202Accepted, ConnectionUpgradeDto.Of(upgrade), $"/api/v1/connections/{id:D}/upgrade")
            : EndpointResults.Problem(error);
    }

    private static async Task<IResult> TestAsync(HttpRequest request, IConnectionManager manager, CancellationToken ct)
    {
        using var body = await ReadAsync(request, ct).ConfigureAwait(false);
        if (body is null)
        {
            return InvalidBody();
        }

        var root = body.RootElement;
        if (!PackageId.Parse(String(root, "packageId")).TryGetValue(out var package, out _) || String(root, "serverType") is not { } serverType)
        {
            return EndpointResults.Problem(CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/packageId"), CommonErrors.RequiredAt("/serverType")]));
        }

        var version = SemVersion.TryParse(String(root, "packageVersion"), out var parsed) ? parsed : null;
        ConnectionId? existing = Guid.TryParse(String(root, "connectionId"), out var c) && c != Guid.Empty ? ConnectionId.From(c) : null;
        var result = await manager.TestAsync(new TestConnectionRequest(package, version, serverType, Settings(root), Secrets(root), existing), ct).ConfigureAwait(false);
        return ApiResults.Ok(new ConnectionTestDto(result.Success, result.Failure, MessageDto.OrNull(result.Message?.ToMessage(package.Value)), ServerIdentityDto.OrNull(result.Identity)));
    }

    private static async Task<IResult> GetDiagnosticsAsync(Guid id, IConnectionManager manager, CancellationToken ct)
    {
        var connectionId = ConnectionId.From(id);
        if (!manager.Get(connectionId).TryGetValue(out var connection, out var error) ||
            !manager.GetDiagnosticActions(connectionId).TryGetValue(out var actions, out error))
        {
            return EndpointResults.Problem(error);
        }

        // The actions are known without the connector: a stopped connection, or one without diagnostics, has no items.
        var read = await manager.GetDiagnosticsAsync(connectionId, ct).ConfigureAwait(false);
        if (!read.TryGetValue(out var items, out error))
        {
            if (error.Code.Value is not (IntegrationErrors.ConnectionNotRunning or IntegrationErrors.NotSupported))
            {
                return EndpointResults.Problem(error);
            }

            items = [];
        }

        return ApiResults.Ok(DiagnosticsDto.Of(items, actions, connection.PackageId.Value));
    }

    private static async Task<IResult> RunDiagnosticActionAsync(Guid id, string actionId, HttpContext http, IConnectionManager manager, CancellationToken ct)
    {
        var connectionId = ConnectionId.From(id);
        if (!manager.Get(connectionId).TryGetValue(out var connection, out var error))
        {
            return EndpointResults.Problem(error);
        }

        using var body = await ReadAsync(http.Request, ct).ConfigureAwait(false);
        if (body is null)
        {
            return InvalidBody();
        }

        // The arguments under "args": the body can grow without colliding with an action's own argument names.
        var args = body.RootElement.TryGetProperty("args", out var given) ? given : JsonDocument.Parse("{}").RootElement;
        if (args.ValueKind != JsonValueKind.Object)
        {
            return EndpointResults.Problem(CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt("/args", "JSON object")]));
        }

        var confirmed = body.RootElement.TryGetProperty("confirm", out var confirm) && confirm.ValueKind == JsonValueKind.True;
        var ran = await manager.RunDiagnosticActionAsync(connectionId, actionId, args.Clone(), confirmed, new ChangeContext(http.CurrentUser().UserId, "api"), ct).ConfigureAwait(false);
        return ran.TryGetValue(out var message, out error)
            ? ApiResults.Ok(new DiagnosticAnswerDto(MessageDto.Of(message.ToMessage(connection.PackageId.Value))))
            : EndpointResults.Problem(error);
    }

    private static ChangeContext Context() => new(null, "api");

    private static ChangeContext Context(HttpContext http) => new(http.CurrentUser().UserId, "api");

    /// <summary>Permission of the connection reads (IRT §10).</summary>
    public const string ViewPermission = "config.integrations.view";

    private const string PublishPermission = "config.publish";

    private const string ApprovePermission = "config.approve";

    /// <summary>Permission of the connection changes.</summary>
    public const string EditPermission = "config.integrations.edit";

    /// <summary>Permission of start, stop, restart and protocol trace.</summary>
    public const string OperatePermission = "config.integrations.operate";

    private static IResult InvalidBody() =>
        EndpointResults.Problem(CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt(string.Empty, "JSON object")]));

    private static IResult Done(Result result, int status) => result.IsSuccess ? Results.StatusCode(status) : EndpointResults.Problem(result.Error);

    private static IResult Status(IConnectionManager manager, Guid id, Result result)
    {
        if (!result.IsSuccess)
        {
            return EndpointResults.Problem(result.Error);
        }

        var connectionId = ConnectionId.From(id);
        return manager.Get(connectionId).TryGetValue(out var connection, out var error)
            ? ApiResults.Ok(ConnectionDto.Of(connection, manager.GetStatus(connectionId)))
            : EndpointResults.Problem(error);
    }

    private static async Task<JsonDocument?> ReadAsync(HttpRequest request, CancellationToken ct)
    {
        try
        {
            var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct).ConfigureAwait(false);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return document;
            }

            document.Dispose();
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? String(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool? Bool(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    private static JsonElement Settings(JsonElement root) =>
        root.TryGetProperty("settings", out var settings) && settings.ValueKind == JsonValueKind.Object ? settings.Clone() : JsonDocument.Parse("{}").RootElement.Clone();

    private static Dictionary<string, string> Secrets(JsonElement root) =>
        root.TryGetProperty("secrets", out var secrets) && secrets.ValueKind == JsonValueKind.Object
            ? secrets.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal)
            : [];

    private static LocalizedName? Name(JsonElement root, List<FieldError> fields)
    {
        if (root.TryGetProperty("name", out var name))
        {
            if (name.ValueKind == JsonValueKind.String)
            {
                return LocalizedName.Of(name.GetString()!);
            }

            if (name.ValueKind == JsonValueKind.Object && name.TryGetProperty("default", out var d) && d.ValueKind == JsonValueKind.String)
            {
                var translations = name.TryGetProperty("translations", out var t) && t.ValueKind == JsonValueKind.Object
                    ? t.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal)
                    : [];
                return new LocalizedName(d.GetString()!, translations);
            }
        }

        fields.Add(CommonErrors.RequiredAt("/name"));
        return null;
    }

    /// <summary>The remote host of a connection (<c>hostId</c>, with <c>hostMode: remote</c>, IHO §9).</summary>
    private static HostId? HostIdOf(JsonElement root, List<FieldError> fields)
    {
        if (!root.TryGetProperty("hostId", out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.String && Guid.TryParse(element.GetString(), out var id) && id != Guid.Empty)
        {
            return HostId.From(id);
        }

        fields.Add(CommonErrors.InvalidFormatAt("/hostId", "uuid"));
        return null;
    }

    private static HostMode? HostModeOf(JsonElement root, List<FieldError> fields)
    {
        if (String(root, "hostMode") is not { } text)
        {
            return null;
        }

        HostMode? mode = text switch
        {
            "inProcess" => HostMode.InProcess,
            "isolated" => HostMode.Isolated,
            "remote" => HostMode.Remote,
            _ => null,
        };
        if (mode is null)
        {
            fields.Add(CommonErrors.NotAllowedAt("/hostMode", ["inProcess", "isolated", "remote"]));
        }

        return mode;
    }

    private static DateTimeOffset? Time(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value) ? value : null;

    private static TimeSpan? Duration(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        try
        {
            return XmlConvert.ToTimeSpan(text);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// The connector's discovery progress as job progress (API §5.6): a percentage when the total is known, else the one
    /// reported before; the connector's stage text when it takes no arguments (a job carries a key only). The end of the
    /// job, not of the connector's counting, is 100 %.
    /// </summary>
    private sealed class DiscoveryJobProgress(IJobProgress job, string package) : IProgress<DiscoveryProgress>
    {
        public const string RunningKey = "jobs.irt.discovery.running";

        private readonly Lock _lock = new();
        private int _percent;
        private string _key = RunningKey;

        public void Report(DiscoveryProgress value)
        {
            ArgumentNullException.ThrowIfNull(value);
            lock (_lock)
            {
                var percent = value.Total is > 0 and var total ? (int)Math.Clamp(100L * value.Done / total, 0, 99) : _percent;
                var key = value.Stage is { Args.Count: 0 } stage ? stage.ToMessage(package).Key : RunningKey;
                if (percent == _percent && key == _key)
                {
                    return;
                }

                (_percent, _key) = (percent, key);
                job.Report(percent, key);
            }
        }
    }
}
