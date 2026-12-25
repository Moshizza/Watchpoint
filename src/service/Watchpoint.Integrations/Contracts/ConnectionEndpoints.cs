using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Api.Contracts;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Internal.Context;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Kernel.Ids;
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
        view.MapGet(string.Empty, (IConnectionManager manager) => EndpointResults.Json(StatusCodes.Status200OK, writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartArray("items");
            foreach (var connection in manager.List())
            {
                Write(writer, connection, manager.GetStatus(connection.Id));
            }

            writer.WriteEndArray();
            writer.WriteNull("nextCursor");
            writer.WriteEndObject();
        })).WithName("Connections_ListConnections").WithSummary("Connections with status");
        view.MapGet("{id:guid}", (Guid id, IConnectionManager manager) =>
            manager.Get(ConnectionId.From(id)).TryGetValue(out var connection, out var error)
                ? EndpointResults.Json(StatusCodes.Status200OK, writer => Write(writer, connection, manager.GetStatus(connection.Id)))
                : EndpointResults.Problem(error)).WithName("Connections_GetConnection").WithSummary("Connection and status");
        view.MapGet("{id:guid}/events", async (Guid id, string? from, string? to, IConnectionManager manager, TimeProvider time, CancellationToken ct) =>
        {
            var until = Time(to) ?? time.GetUtcNow().AddSeconds(1);
            var since = Time(from) ?? until.AddDays(-1);
            if (!manager.Get(ConnectionId.From(id)).IsSuccess)
            {
                return EndpointResults.Problem(IntegrationErrors.ConnectionNotFoundError(ConnectionId.From(id)));
            }

            var events = await manager.GetEventsAsync(ConnectionId.From(id), since, until, ct).ConfigureAwait(false);
            return EndpointResults.Json(StatusCodes.Status200OK, writer =>
            {
                writer.WriteStartObject();
                writer.WriteStartArray("items");
                foreach (var e in events)
                {
                    writer.WriteStartObject();
                    writer.WriteString("at", e.At.UtcDateTime);
                    writer.WriteString("state", ConnectionColumns.StateText(e.State));
                    WriteMessage(writer, "reason", e.Reason);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            });
        }).WithName("Connections_ListConnectionEvents").WithSummary("Connection state timeline");

        // Changes (IRT §10): configuration permissions, desktop client only (API §5.3).
        var edit = group.MapGroup(string.Empty).RequirePermission(EditPermission).ConfigurationEndpoint();
        var operate = group.MapGroup(string.Empty).RequirePermission(OperatePermission).ConfigurationEndpoint();
        edit.MapPost(string.Empty, CreateAsync).WithName("Connections_CreateConnection").WithSummary("Create a connection");
        edit.MapPatch("{id:guid}", UpdateAsync).Versioned().WithName("Connections_UpdateConnection").WithSummary("Update a connection (If-Match)");
        edit.MapDelete("{id:guid}", async (Guid id, bool? deleteDevices, IConnectionManager manager, CancellationToken ct) =>
            Done(await manager.DeleteAsync(ConnectionId.From(id), deleteDevices ?? false, Context(), ct).ConfigureAwait(false), StatusCodes.Status204NoContent))
            .WithName("Connections_DeleteConnection").WithSummary("Delete a connection");
        operate.MapPost("{id:guid}/start", async (Guid id, IConnectionManager manager, CancellationToken ct) =>
            Status(manager, id, await manager.StartAsync(ConnectionId.From(id), ct).ConfigureAwait(false))).WithName("Connections_StartConnection");
        operate.MapPost("{id:guid}/stop", async (Guid id, IConnectionManager manager, CancellationToken ct) =>
            Status(manager, id, await manager.StopAsync(ConnectionId.From(id), ct).ConfigureAwait(false))).WithName("Connections_StopConnection");
        operate.MapPost("{id:guid}/restart", async (Guid id, IConnectionManager manager, CancellationToken ct) =>
            Status(manager, id, await manager.RestartAsync(ConnectionId.From(id), ct).ConfigureAwait(false))).WithName("Connections_RestartConnection");
        edit.MapPost("test", TestAsync).WithName("Connections_TestConnection").WithSummary("Test unsaved settings");
        edit.MapPost("{id:guid}/upgrade/check", CheckUpgradeAsync)
            .WithName("Connections_CheckUpgrade").WithSummary("Check an upgrade to another package version without changing anything");
        // An upgrade changes settings without a publication: it needs the right to publish as well as to edit.
        var upgrade = group.MapGroup(string.Empty).RequirePermission(EditPermission).RequirePermission(PublishPermission).ConfigurationEndpoint();
        upgrade.MapPost("{id:guid}/upgrade", StartUpgradeAsync)
            .WithName("Connections_StartUpgrade").WithSummary("Upgrade to another package version; rolls back when it does not prove itself");
        upgrade.MapPost("{id:guid}/upgrade/cancel", async (Guid id, HttpContext http, IConnectionUpgrades upgrades, CancellationToken ct) =>
        {
            var cancelled = await upgrades.CancelUpgradeAsync(ConnectionId.From(id), new ChangeContext(http.CurrentUser().UserId, "api"), ct).ConfigureAwait(false);
            return cancelled.IsSuccess ? Results.NoContent() : EndpointResults.Problem(cancelled.Error);
        }).WithName("Connections_CancelUpgrade").WithSummary("Give up the upgrade under way: the connection goes back");
        upgrade.MapPost("upgrades", CreateBatchAsync).WithName("Connections_CreateUpgradeBatch").WithSummary("Upgrade several connections one after the other");
        upgrade.MapPost("upgrades/{batchId:guid}/cancel", async (Guid batchId, HttpContext http, IUpgradeBatches batches, CancellationToken ct) =>
        {
            var cancelled = await batches.CancelBatchAsync(batchId, new ChangeContext(http.CurrentUser().UserId, "api"), ct).ConfigureAwait(false);
            return cancelled.IsSuccess ? Results.NoContent() : EndpointResults.Problem(cancelled.Error);
        }).WithName("Connections_CancelUpgradeBatch").WithSummary("No further connection of the batch is upgraded");
        var approve = group.MapGroup(string.Empty).RequirePermission(ApprovePermission).ConfigurationEndpoint();
        approve.MapPost("upgrades/{batchId:guid}/approve", async (Guid batchId, HttpContext http, IUpgradeBatches batches, CancellationToken ct) =>
        {
            var approved = await batches.ApproveBatchAsync(batchId, new ChangeContext(http.CurrentUser().UserId, "api"), ct).ConfigureAwait(false);
            return approved.TryGetValue(out var batch, out var error)
                ? EndpointResults.Json(StatusCodes.Status200OK, writer => Write(writer, batch))
                : EndpointResults.Problem(error);
        }).WithName("Connections_ApproveUpgradeBatch").WithSummary("Approve a requested upgrade (not one's own)");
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
        }).WithName("Connections_RejectUpgradeBatch").WithSummary("Refuse a requested upgrade");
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
            return EndpointResults.Json(StatusCodes.Status200OK, writer =>
            {
                writer.WriteStartObject();
                writer.WriteStartArray("items");
                foreach (var batch in found)
                {
                    Write(writer, batch);
                }

                writer.WriteEndArray();
                writer.WriteNull("nextCursor");
                writer.WriteEndObject();
            });
        }).WithName("Connections_ListUpgradeBatches").WithSummary("Bulk upgrades and requested upgrades, newest first");
        // Readable by those who see integrations and by those who approve; what they see of each connection is checked again.
        group.MapGroup(string.Empty).RequireAuthentication().MapGet("upgrades/{batchId:guid}", GetBatchAsync)
            .WithName("Connections_GetUpgradeBatch").WithSummary("A bulk upgrade or requested upgrade, with what it would still change");
        view.MapGet("{id:guid}/upgrade", async (Guid id, IConnectionUpgrades upgrades, CancellationToken ct) =>
            await upgrades.GetUpgradeAsync(ConnectionId.From(id), ct).ConfigureAwait(false) is { } latest
                ? EndpointResults.Json(StatusCodes.Status200OK, writer => Write(writer, latest))
                : Results.NoContent()).WithName("Connections_GetUpgrade").WithSummary("The newest upgrade of the connection");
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
                    ? Result.Success<JsonElement?>(ToElement(writer => WriteInventory(writer, snapshot)))
                    : (Result<JsonElement?>)failure;
            });
            return ApiResults.Accepted(job);
        }).WithName("Connections_DiscoverConnection").WithSummary("Start a discovery job (202)");
        edit.MapPost("{id:guid}/rediscover", async (Guid id, IConnectionManager manager, CancellationToken ct) =>
        {
            var reconciled = await manager.DescribeAndReconcileAsync(ConnectionId.From(id), ct).ConfigureAwait(false);
            return reconciled.TryGetValue(out var result, out var error)
                ? EndpointResults.Json(StatusCodes.Status200OK, writer => WriteReconciliation(writer, result))
                : EndpointResults.Problem(error);
        }).WithName("Connections_RediscoverConnection").WithSummary("Describe and reconcile now");
        operate.MapPost("{id:guid}/protocol-trace", async (Guid id, HttpRequest request, IConnectionManager manager, CancellationToken ct) =>
        {
            using var body = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct).ConfigureAwait(false);
            if (!body.RootElement.TryGetProperty("duration", out var duration) || Duration(duration.GetString()) is not { } value)
            {
                return EndpointResults.Problem(CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt("/duration", "ISO 8601 duration")]));
            }

            return Status(manager, id, await manager.SetProtocolTraceAsync(ConnectionId.From(id), value, ct).ConfigureAwait(false));
        }).WithName("Connections_StartProtocolTrace").WithSummary("Enable the protocol trace for a duration");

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
        }).WithName("Connections_DownloadProtocolTrace").WithSummary("Download the protocol trace (text, secrets masked)");
        inspect.MapGet("{id:guid}/diagnostics", GetDiagnosticsAsync)
            .WithName("Connections_GetDiagnostics").WithSummary("Diagnostics of the running connector and the actions it offers");
        operate.MapPost("{id:guid}/diagnostics/{actionId}", RunDiagnosticActionAsync)
            .WithName("Connections_RunDiagnosticAction").WithSummary("Run a diagnostic action of the running connector");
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
        return EndpointResults.Json(StatusCodes.Status201Created, writer => Write(writer, connection, manager.GetStatus(id)), $"/api/v1/connections/{id.Value:D}");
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
        var updated = await manager.UpdateAsync(connectionId, update, expected, Context(), ct).ConfigureAwait(false);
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
            ? EndpointResults.Json(StatusCodes.Status200OK, writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("fromVersion", preview.FromVersion.ToString());
                writer.WriteString("toVersion", preview.ToVersion.ToString());
                writer.WritePropertyName("settings");
                preview.Settings.WriteTo(writer);
                writer.WriteEndObject();
            })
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
        return EndpointResults.Json(StatusCodes.Status200OK, writer => Write(writer, batch, changes, requestedByName));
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
        EndpointResults.Json(StatusCodes.Status202Accepted, writer => Write(writer, batch), $"/api/v1/connections/upgrades/{batch.Id:D}");

    private static void Write(Utf8JsonWriter writer, UpgradeBatch batch, IReadOnlyList<UpgradeChange>? changes = null, string? requestedByName = null)
    {
        static string Text(Enum value) => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());
        static string? Time(DateTimeOffset? at) => at?.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture);

        writer.WriteStartObject();
        writer.WriteString("id", batch.Id.ToString("D"));
        writer.WriteString("toVersion", batch.ToVersion.ToString());
        writer.WriteString("status", Text(batch.Status));
        writer.WriteStartArray("items");
        foreach (var item in batch.Items)
        {
            writer.WriteStartObject();
            writer.WriteString("connectionId", item.Connection.Value.ToString("D"));
            writer.WriteString("status", Text(item.Status));
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteString("requestedBy", batch.RequestedBy.Value.ToString("D"));
        writer.WriteString("requestedByName", requestedByName);
        writer.WriteString("requestedAt", batch.RequestedAt.UtcDateTime);
        writer.WriteString("approvedBy", batch.ApprovedBy?.Value.ToString("D"));
        writer.WriteString("expiresAt", Time(batch.ExpiresAt));
        writer.WriteString("stoppedAt", batch.StoppedAt?.Value.ToString("D"));
        WriteMessage(writer, "reason", batch.Reason);
        writer.WriteString("nextAt", Time(batch.NextAt));
        writer.WriteString("finishedAt", Time(batch.FinishedAt));
        if (changes is not null)
        {
            writer.WriteStartArray("changes");
            foreach (var change in changes)
            {
                writer.WriteStartObject();
                writer.WriteString("connectionId", change.Connection.Value.ToString("D"));
                WriteName(writer, change.Name);
                writer.WriteString("packageId", change.PackageId);
                writer.WriteString("serverType", change.ServerType);
                writer.WritePropertyName("current");
                change.Current.WriteTo(writer);
                writer.WritePropertyName("next");
                if (change.Next is { } next)
                {
                    next.WriteTo(writer);
                }
                else
                {
                    writer.WriteNullValue();
                }

                writer.WriteString("problem", change.Problem);
                writer.WriteStartArray("newSecrets");
                foreach (var field in change.NewSecrets)
                {
                    writer.WriteStringValue(field);
                }

                writer.WriteEndArray();
                writer.WriteBoolean("changedSinceRequest", change.ChangedSinceRequest);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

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
            ? EndpointResults.Json(StatusCodes.Status202Accepted, writer => Write(writer, upgrade), $"/api/v1/connections/{id:D}/upgrade")
            : EndpointResults.Problem(error);
    }

    private static void Write(Utf8JsonWriter writer, ConnectionUpgrade upgrade)
    {
        writer.WriteStartObject();
        writer.WriteString("connectionId", upgrade.Connection.Value.ToString("D"));
        writer.WriteString("fromVersion", upgrade.FromVersion.ToString());
        writer.WriteString("toVersion", upgrade.ToVersion.ToString());
        writer.WriteString("phase", JsonNamingPolicy.CamelCase.ConvertName(upgrade.Phase.ToString()));
        WriteMessage(writer, "reason", upgrade.Reason);
        writer.WriteString("startedAt", upgrade.StartedAt.UtcDateTime);
        writer.WriteString("finishedAt", upgrade.FinishedAt?.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        writer.WriteBoolean("instanceAbandoned", upgrade.InstanceAbandoned);
        writer.WriteString("eventsMissingSince", upgrade.EventsMissingSince?.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        writer.WriteEndObject();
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
        return EndpointResults.Json(StatusCodes.Status200OK, writer =>
        {
            writer.WriteStartObject();
            writer.WriteBoolean("success", result.Success);
            if (result.Failure is { } failure)
            {
                writer.WriteString("failure", JsonNamingPolicy.CamelCase.ConvertName(failure.ToString()));
            }
            else
            {
                writer.WriteNull("failure");
            }

            WriteMessage(writer, "message", result.Message?.ToMessage(package.Value));
            WriteIdentity(writer, result.Identity);
            writer.WriteEndObject();
        });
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

        return EndpointResults.Json(StatusCodes.Status200OK, writer => WriteDiagnostics(writer, items, actions, connection.PackageId.Value));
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
        var args = body.RootElement.TryGetProperty("args", out var given) ? given : ToElement(EmptyObject);
        if (args.ValueKind != JsonValueKind.Object)
        {
            return EndpointResults.Problem(CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt("/args", "JSON object")]));
        }

        var confirmed = body.RootElement.TryGetProperty("confirm", out var confirm) && confirm.ValueKind == JsonValueKind.True;
        var ran = await manager.RunDiagnosticActionAsync(connectionId, actionId, args.Clone(), confirmed, new ChangeContext(http.CurrentUser().UserId, "api"), ct).ConfigureAwait(false);
        return ran.TryGetValue(out var message, out error)
            ? EndpointResults.Json(StatusCodes.Status200OK, writer =>
            {
                writer.WriteStartObject();
                WriteMessage(writer, "message", message.ToMessage(connection.PackageId.Value));
                writer.WriteEndObject();
            })
            : EndpointResults.Problem(error);
    }

    private static void EmptyObject(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteEndObject();
    }

    private static ChangeContext Context() => new(null, "api");

    /// <summary>Permission of the connection reads (IRT §10).</summary>
    public const string ViewPermission = "config.integrations.view";

    private const string PublishPermission = "config.publish";

    private const string ApprovePermission = "config.approve";

    /// <summary>Permission of the connection changes.</summary>
    public const string EditPermission = "config.integrations.edit";

    /// <summary>Permission of start, stop, restart and protocol trace.</summary>
    public const string OperatePermission = "config.integrations.operate";

    private static JsonElement ToElement(Action<Utf8JsonWriter> write)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(writer);
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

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
            ? EndpointResults.Json(StatusCodes.Status200OK, writer => Write(writer, connection, manager.GetStatus(connectionId)))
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

    private static void WriteName(Utf8JsonWriter writer, LocalizedName name)
    {
        writer.WriteStartObject("name");
        writer.WriteString("default", name.Default);
        writer.WriteStartObject("translations");
        foreach (var (culture, text) in name.Translations)
        {
            writer.WriteString(culture, text);
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void Write(Utf8JsonWriter writer, Connection connection, ConnectionStatus status)
    {
        writer.WriteStartObject();
        writer.WriteString("id", connection.Id.Value.ToString("D"));
        WriteName(writer, connection.Name);
        writer.WriteString("packageId", connection.PackageId.Value);
        writer.WriteString("packageVersion", connection.PackageVersion.ToString());
        writer.WriteString("updateAvailable", status.UpdateAvailable?.ToString());
        writer.WriteBoolean("upgrading", status.Upgrading);
        writer.WriteString("serverType", connection.ServerType);
        writer.WritePropertyName("settings");
        connection.Settings.WriteTo(writer);
        writer.WriteStartObject("secrets");
        foreach (var field in connection.Secrets.Keys.Order(StringComparer.Ordinal))
        {
            // Never a value, never a secret id: only that the field is set.
            writer.WriteString(field, "set");
        }

        writer.WriteEndObject();
        writer.WriteString("locationId", connection.LocationId.Value.ToString("D"));
        writer.WriteString("hostMode", ConnectionColumns.HostModeText(connection.HostMode));
        if (connection.HostId is { } host)
        {
            writer.WriteString("hostId", host.Value.ToString("D"));
        }
        else
        {
            writer.WriteNull("hostId");
        }

        writer.WriteBoolean("enabled", connection.Enabled);
        writer.WriteBoolean("autoImport", connection.AutoImport);
        writer.WriteString("describeInterval", XmlConvert.ToString(connection.DescribeInterval));
        if (connection.ProtocolTraceUntil is { } trace)
        {
            writer.WriteString("protocolTraceUntil", trace.UtcDateTime);
        }
        else
        {
            writer.WriteNull("protocolTraceUntil");
        }

        writer.WriteNumber("version", connection.Version);
        writer.WriteStartObject("status");
        writer.WriteString("state", ConnectionColumns.StateText(status.State));
        WriteMessage(writer, "reason", status.Reason);
        writer.WriteString("since", status.Since.UtcDateTime);
        writer.WriteNumber("restartCount", status.RestartCount);
        if (status.LastConnectedAt is { } connected)
        {
            writer.WriteString("lastConnectedAt", connected.UtcDateTime);
        }
        else
        {
            writer.WriteNull("lastConnectedAt");
        }

        writer.WriteStartObject("counters");
        writer.WriteNumber("observationsAccepted", status.Counters.ObservationsAccepted);
        writer.WriteNumber("observationsRejected", status.Counters.ObservationsRejected);
        writer.WriteNumber("unknownDevices", status.Counters.UnknownDevices);
        writer.WriteNumber("commandsSucceeded", status.Counters.CommandsSucceeded);
        writer.WriteNumber("commandsFailed", status.Counters.CommandsFailed);
        writer.WriteNumber("commandLatencyP95Ms", status.Counters.CommandLatencyP95Ms);
        writer.WriteNumber("sourceTimesBack", status.Counters.SourceTimesBack);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteMessage(Utf8JsonWriter writer, string property, Message? message)
    {
        if (message is null)
        {
            writer.WriteNull(property);
            return;
        }

        writer.WriteStartObject(property);
        writer.WriteString("key", message.Key);
        writer.WriteStartObject("args");
        foreach (var (name, value) in message.Args)
        {
            writer.WriteString(name, Convert.ToString(value, CultureInfo.InvariantCulture));
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteIdentity(Utf8JsonWriter writer, ServerIdentity? identity)
    {
        if (identity is null)
        {
            writer.WriteNull("identity");
            return;
        }

        writer.WriteStartObject("identity");
        writer.WriteString("model", identity.Model);
        writer.WriteString("version", identity.Version);
        writer.WriteString("serial", identity.Serial);
        writer.WriteEndObject();
    }

    private static void WriteDiagnostics(Utf8JsonWriter writer, IReadOnlyList<DiagnosticItem> items, IReadOnlyList<ConnectorDiagnosticAction> actions, string package)
    {
        writer.WriteStartObject();
        writer.WriteStartArray("items");
        foreach (var item in items)
        {
            writer.WriteStartObject();
            writer.WriteString("id", item.Id);
            WriteMessage(writer, "label", item.Label.ToMessage(package));
            writer.WritePropertyName("value");
            JsonSerializer.Serialize(writer, item.Value, ApiJson.Options);
            writer.WriteString("level", JsonNamingPolicy.CamelCase.ConvertName(item.Level.ToString()));
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteStartArray("actions");
        foreach (var action in actions)
        {
            writer.WriteStartObject();
            writer.WriteString("id", action.Id);
            if (action.Parameters is { } parameters)
            {
                writer.WritePropertyName("parameters");
                parameters.WriteTo(writer);
            }

            writer.WriteBoolean("writesToDevice", action.WritesToDevice);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteInventory(Utf8JsonWriter writer, InventorySnapshot snapshot)
    {
        writer.WriteStartObject();
        writer.WriteBoolean("isComplete", snapshot.IsComplete);
        writer.WriteStartArray("servers");
        foreach (var server in snapshot.Servers)
        {
            writer.WriteStartObject();
            writer.WriteString("nativeId", server.NativeId);
            writer.WriteString("typeId", server.TypeId);
            writer.WriteString("typeVersion", server.TypeVersion);
            writer.WriteString("vendorName", server.VendorName);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteStartArray("devices");
        foreach (var device in snapshot.Devices)
        {
            writer.WriteStartObject();
            writer.WriteString("nativeId", device.NativeId);
            writer.WriteString("serverNativeId", device.ServerNativeId);
            writer.WriteString("parentNativeId", device.ParentNativeId);
            writer.WriteString("typeId", device.TypeId);
            writer.WriteString("typeVersion", device.TypeVersion);
            writer.WriteString("vendorName", device.VendorName);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteReconciliation(Utf8JsonWriter writer, ReconciliationResult result)
    {
        writer.WriteStartObject();
        writer.WriteNumber("unchanged", result.Unchanged);
        writer.WriteNumber("updated", result.Updated);
        writer.WriteNumber("orphaned", result.Orphaned);
        writer.WriteNumber("restored", result.Restored);
        writer.WriteNumber("newDiscovered", result.NewDiscovered);
        writer.WriteNumber("imported", result.Imported);
        writer.WriteStartArray("warnings");
        foreach (var warning in result.Warnings)
        {
            writer.WriteStartObject();
            writer.WriteString("code", warning.Code);
            writer.WriteString("nativeId", warning.NativeId);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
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
