using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Primitives;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Internal;
using Watchpoint.Registry.Internal.Api;

namespace Watchpoint.Registry.Contracts;

/// <summary>The registry endpoints (REG §11) on the API framework.</summary>
public static class RegistryEndpoints
{
    /// <summary>Permission of the reads (M1 fallback: any authenticated user; M3: scopes via RGT).</summary>
    public const string ViewPermission = "operate.devices.view";

    /// <summary>Permission of the writes (M1–M2: administrators).</summary>
    public const string EditPermission = "config.registry.edit";

    private const string ConfigurationView = "configuration";

    // Any of them opens view=configuration: the editors and pickers of each configuration area need whole lists.
    private static readonly string[] ConfigurationViewPermissions =
        ["config.registry.view", "config.rights.view", "config.alarms.view", "config.integrations.view"];

    /// <summary>Maps the registry endpoints.</summary>
    /// <param name="endpoints">The route builder.</param>
    /// <returns><paramref name="endpoints"/>.</returns>
    public static IEndpointRouteBuilder MapRegistryEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var api = endpoints.MapGroup("/api/v1");

        var site = api.MapGroup(string.Empty).WithTags("Site").RequirePermission(ViewPermission);
        site.MapGet("/site", ([FromServices] IRegistryReader r) => HttpResults.Versioned(r.Site, r.Site.Version)).OperationRead().Produces<Site>().WithName("Site_GetSite");

        var locations = api.MapGroup("/locations").WithTags("Locations").RequireAuthentication();
        locations.MapGet("/", ListLocationsAsync).OperationRead().Produces<PageDto<LocationDto>>().WithName("Locations_ListLocations")
            .WithSummary("The visible tree (view=configuration: the whole tree), flat, ordered by path");
        locations.MapGet("/{id:guid}", GetLocationAsync).OperationRead().Produces<LocationWithAncestorsDto>().WithName("Locations_GetLocation").WithSummary("One location with its ancestors");

        var tags = api.MapGroup(string.Empty).WithTags("Tags").RequireAuthentication();
        tags.MapGet("/tags", ListTagsAsync).OperationRead().Produces<PageDto<Tag>>().WithName("Tags_ListTags");
        tags.MapGet("/tag-families", ListTagFamiliesAsync).OperationRead().Produces<PageDto<TagFamily>>().WithName("Tags_ListTagFamilies");

        api.MapGet("/custom-fields", ListCustomFieldsAsync).WithTags("CustomFields").RequireAuthentication().Produces<PageDto<CustomFieldDefinition>>().WithName("CustomFields_ListCustomFields")
            .WithSummary("The definitions of the custom fields (target=device, server or location), ordered by target and key");

        var servers = api.MapGroup("/servers").WithTags("Servers").RequireAuthentication();
        servers.MapGet("/", ListServersAsync).WithPaging().OperationRead().Produces<PageDto<ServerDto>>().WithName("Servers_ListServers");
        servers.MapGet("/{id:guid}", GetServerAsync).OperationRead().Produces<ServerDto>().WithName("Servers_GetServer");

        var devices = api.MapGroup("/devices").WithTags("Devices");
        var read = devices.MapGroup(string.Empty).RequirePermission(ViewPermission);
        read.MapGet("/", ListDevicesAsync).WithPaging().OperationRead().Produces<PageDto<DeviceDto>>().WithName("Devices_ListDevices").WithSummary("Devices matching the filters (location = subtree)");
        read.MapGet("/{id:guid}", GetDeviceAsync).OperationRead().Produces<DeviceDto>().WithName("Devices_GetDevice").WithSummary("One device, displayName in the caller's culture");
        var related = devices.MapGroup(string.Empty).RequireAuthentication();
        related.MapGet("/{id:guid}/children", ListChildrenAsync).OperationRead().Produces<PageDto<DeviceDto>>().WithName("Devices_ListChildren");
        related.MapGet("/{id:guid}/links", ListLinksAsync).OperationRead().Produces<PageDto<DeviceLink>>().WithName("Devices_ListLinks");
        devices.MapPatch("/{id:guid}", PatchDeviceAsync).RequirePermission(EditPermission).ConfigurationEndpoint().Versioned()
            .Produces<DeviceDto>().Produces<DraftOfEditDto>(StatusCodes.Status202Accepted)
            .WithName("Devices_PatchDevice").WithSummary("JSON Merge Patch of name, locationId, tags, enabled, maintenance, attributes, customFields, geometry (If-Match)");

        var connections = api.MapGroup("/connections/{id:guid}/discovered").WithTags("Discovered");
        connections.MapGet("/", ListDiscoveredAsync).RequirePermission("config.integrations.view").Produces<PageDto<DiscoveredDto>>().WithName("Discovered_ListDiscovered");
        connections.MapPost("/import", ImportAsync).RequirePermission(EditPermission).ConfigurationEndpoint().Produces<ImportedDto>().WithName("Discovered_ImportDiscovered")
            .WithSummary("Import discovered devices, in parts: what the registry refuses is left out and told");
        connections.MapGet("/counts", CountDiscoveredAsync).RequirePermission("config.integrations.view").Produces<DiscoveredCountsDto>().WithName("Discovered_CountDiscovered")
            .WithSummary("How many discovered devices are new, ignored and imported: how far an import is");
        connections.MapPost("/ignore", IgnoreAsync).RequirePermission(EditPermission).ConfigurationEndpoint().Produces(StatusCodes.Status204NoContent).WithName("Discovered_IgnoreDiscovered");

        api.MapPost("/registry/batch", ApplyBatchAsync).WithTags("Registry").RequirePermission(EditPermission).ConfigurationEndpoint().Idempotent()
            .Produces<BatchAppliedDto>().WithName("Registry_ApplyBatch").WithSummary("Apply a registry change batch");
        return endpoints;
    }

    /// <summary>
    /// Binds the device filters of <c>GET /api/v1/devices</c> (REG §11): <c>server</c>, <c>location</c> (subtree),
    /// <c>type</c>, <c>category</c>, <c>capability</c>, <c>tag</c> (all), <c>anyTag</c>, <c>text</c>, <c>enabled</c>,
    /// <c>maintenance</c>, <c>orphaned</c>, <c>parent</c>, <c>roots</c>, <c>id</c> (at most 100), <c>sort</c>; list filters repeat or are comma-separated.
    /// The visible scope of the caller becomes <see cref="DeviceQuery.Within"/>.
    /// </summary>
    /// <param name="http">The HTTP context.</param>
    /// <param name="scope">The caller's visible scope.</param>
    /// <returns>The query, or field errors on <c>/query/…</c>.</returns>
    public static Result<DeviceQuery> BindDeviceQuery(HttpContext http, IVisibleScope scope)
    {
        ArgumentNullException.ThrowIfNull(http);
        return BindDeviceQuery(http.Request.Query, scope);
    }

    /// <summary>Binds the device filters (see <see cref="BindDeviceQuery(HttpContext, IVisibleScope)"/>) from any query collection, e.g. the live <c>devices</c> topic filter.</summary>
    /// <param name="q">The filters, keyed as the REST query parameters.</param>
    /// <param name="scope">The caller's visible scope.</param>
    /// <returns>The query, or field errors on <c>/query/…</c>.</returns>
    public static Result<DeviceQuery> BindDeviceQuery(IQueryCollection q, IVisibleScope scope)
    {
        ArgumentNullException.ThrowIfNull(q);
        ArgumentNullException.ThrowIfNull(scope);
        var errors = new List<FieldError>();
        var ids = Guids(q, "id", errors, DeviceId.From);
        if (ids?.Count > DeviceQuery.MaxIds)
        {
            errors.Add(FieldError.Create("/query/id", CommonErrorCodes.ValueOutOfRange, ("min", 0L), ("max", (long)DeviceQuery.MaxIds)));
        }

        var query = new DeviceQuery(
            Servers: Guids(q, "server", errors, ServerId.From),
            LocationsSubtree: Guids(q, "location", errors, LocationId.From),
            Types: Strings(q, "type", errors, TypeId.Parse),
            Categories: Strings(q, "category", errors, c => Enum.TryParse<Category>(c, ignoreCase: true, out var v) && Enum.IsDefined(v) && !int.TryParse(c, out _)
                ? Result.Success(v) : (Result<Category>)CommonErrors.InvalidFormat("category")),
            Capabilities: Strings(q, "capability", errors, CapabilityId.Parse),
            TagsAll: Guids(q, "tag", errors, TagId.From),
            TagsAny: Guids(q, "anyTag", errors, TagId.From),
            Text: q.TryGetValue("text", out var text) && !StringValues.IsNullOrEmpty(text) ? text.ToString() : null,
            Enabled: Bool(q, "enabled", errors),
            Maintenance: Bool(q, "maintenance", errors),
            Orphaned: Bool(q, "orphaned", errors),
            Parent: Guids(q, "parent", errors, DeviceId.From) is [var parent] ? parent : null,
            RootsOnly: Bool(q, "roots", errors) ?? false,
            Within: scope.IsEverything ? null : scope.Devices,
            Ids: ids);
        return errors.Count > 0 ? CommonErrors.ValidationFailed(errors) : query;
    }

    private static async Task<IResult> ListDevicesAsync(HttpContext http, [FromServices] IRegistryReader registry)
    {
        var user = http.CurrentUser();
        var scope = await user.GetVisibleScopeAsync(PermissionCode.FromTrusted(ViewPermission), http.RequestAborted).ConfigureAwait(false);
        var bound = BindDeviceQuery(http, scope);
        var paging = http.Paging(DeviceQuery.SortFields, DeviceQuery.DefaultSort);
        if (!bound.TryGetValue(out var query, out var error) || !paging.TryGetValue(out var p, out error))
        {
            return HttpResults.Problem(Merge(bound, paging) ?? error);
        }

        var page = registry.QueryDevices(query with { Sort = p.Sort }, p.Page);
        return ApiResults.Page(page.Items.Select(d => DeviceDto.Of(d, user.Language, registry)).ToList(), page.NextCursor);
    }

    private static async Task<IResult> GetDeviceAsync(Guid id, HttpContext http, [FromServices] IRegistryReader registry)
    {
        var user = http.CurrentUser();
        var deviceId = DeviceId.From(id);
        var scope = await user.GetVisibleScopeAsync(PermissionCode.FromTrusted(ViewPermission), http.RequestAborted).ConfigureAwait(false);
        if (!scope.IsEverything && scope.Devices?.Contains(deviceId) != true)
        {
            return HttpResults.Problem(RegistryErrors.DeviceNotFound(id.ToString()));
        }

        return HttpResults.From(registry.GetDevice(deviceId), d => HttpResults.Versioned(DeviceDto.Of(d, user.Language, registry), d.Version));
    }

    private static async Task<IResult> PatchDeviceAsync(Guid id, HttpContext http, [FromServices] IRegistryReader registry, [FromServices] IRegistryWriter writer,
        [FromServices] ITypeCatalog types, [FromServices] IValueValidator values, [FromServices] IRegistryQuickEditRouter? router = null, [FromServices] IRegistryWriteAuthorizer? authorizer = null)
    {
        using var body = await ReadJsonAsync(http).ConfigureAwait(false);
        if (body is null)
        {
            return HttpResults.Problem(ApiErrors.RequestInvalid());
        }

        var errors = new List<FieldError>();
        var patch = RegistryJson.ParseDevicePatch(body.RootElement, string.Empty, errors);
        if (patch is null)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed(errors));
        }

        var deviceId = DeviceId.From(id);
        var user = http.CurrentUser();
        var current = registry.GetDevice(deviceId);
        if (InvalidAttributes(current, patch, types, values) is { } invalid)
        {
            return HttpResults.Problem(invalid);
        }

        // The same for custom fields and geometry.
        if (current.TryGetValue(out var device, out _)
            && DeviceFieldRules.CheckPatch(device, patch, registry.GetCustomFields(CustomFieldTarget.Device).ToDictionary(f => f.Id)) is { Count: > 0 } fields)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed(fields));
        }

        if (router is not null)
        {
            var routed = await router.PatchDeviceAsync(deviceId, patch, http.ExpectedVersion(), user.UserId, http.RequestAborted).ConfigureAwait(false);
            if (routed.Handled)
            {
                if (routed.Error is { } routedError)
                {
                    return HttpResults.Problem(routedError);
                }

                if (routed.AwaitingApproval)
                {
                    return Results.Json(new DraftOfEditDto(routed.DraftId), ApiJson.Options, statusCode: StatusCodes.Status202Accepted);
                }

                return HttpResults.From(registry.GetDevice(deviceId), d => HttpResults.Versioned(DeviceDto.Of(d, user.Language, registry), d.Version));
            }
        }

        var batch = new RegistryChangeBatch([new RegistryChange.PatchDevice(deviceId, patch, http.ExpectedVersion())]);
        if (authorizer?.MayApply(user.UserId, batch) == false)
        {
            return HttpResults.Problem(ForbiddenThere);
        }

        var applied = await writer.ApplyAsync(batch,
            new ChangeContext(user.UserId, RegistryWriter.ApiOrigin, null, null), http.RequestAborted).ConfigureAwait(false);
        if (!applied.IsSuccess)
        {
            return HttpResults.Problem(applied.Error);
        }

        return HttpResults.From(registry.GetDevice(deviceId), d => HttpResults.Versioned(DeviceDto.Of(d, user.Language, registry), d.Version));
    }

    private static async Task<IResult> ApplyBatchAsync(HttpContext http, [FromServices] IRegistryWriter writer, [FromServices] IRegistryWriteAuthorizer? authorizer = null,
        [FromServices] IRegistryQuickEditRouter? router = null)
    {
        using var body = await ReadJsonAsync(http).ConfigureAwait(false);
        if (body is null)
        {
            return HttpResults.Problem(ApiErrors.RequestInvalid());
        }

        var batch = RegistryJson.ParseBatch(body.RootElement);
        if (!batch.TryGetValue(out var changes, out var error))
        {
            return HttpResults.Problem(error);
        }

        var actor = http.CurrentUser().UserId;
        if (authorizer?.MayApply(actor, changes) == false)
        {
            return HttpResults.Problem(ForbiddenThere);
        }

        if (router is not null && await router.RefuseBatchAsync(changes, actor, http.RequestAborted).ConfigureAwait(false) is { } refused)
        {
            return HttpResults.Problem(refused);
        }

        var comment = body.RootElement.TryGetProperty("comment", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        var applied = await writer.ApplyAsync(changes, new ChangeContext(actor, RegistryWriter.ApiOrigin, null, comment), http.RequestAborted).ConfigureAwait(false);
        if (applied.IsSuccess && router is not null)
        {
            await router.BatchAppliedAsync(changes, actor, comment).ConfigureAwait(false);
        }

        return HttpResults.From(applied, () => Results.Json(new BatchAppliedDto(changes.Changes.Count), ApiJson.Options));
    }

    private static async Task<IResult> ListLocationsAsync(HttpContext http, string? view, [FromServices] IRegistryReader registry)
    {
        var read = await ReadScopeAsync(http, view, registry).ConfigureAwait(false);
        return read.Refusal ?? ApiResults.Page(registry.GetLocationTree().Where(l => read.Visible?.Locations.Contains(l.Id) != false)
            .Select(l => LocationDto.Of(l, view is null ? null : registry)).ToList(), null);
    }

    private static async Task<IResult> GetLocationAsync(Guid id, HttpContext http, string? view, [FromServices] IRegistryReader registry)
    {
        var read = await ReadScopeAsync(http, view, registry).ConfigureAwait(false);
        var locationId = LocationId.From(id);
        if (read.Refusal is not null)
        {
            return read.Refusal;
        }

        if (read.Visible is { } v && !v.Locations.Contains(locationId))
        {
            return HttpResults.Problem(RegistryErrors.LocationNotFound(id.ToString()));
        }

        return HttpResults.From(registry.GetLocation(locationId),
            l => HttpResults.Versioned(new LocationWithAncestorsDto(LocationDto.Of(l, view is null ? null : registry), [.. registry.GetAncestors(l.Id).Select(a => LocationDto.Of(a, null))]), l.Version));
    }

    private static async Task<IResult> ListTagsAsync(HttpContext http, string? view, [FromServices] IRegistryReader registry)
    {
        var read = await ReadScopeAsync(http, view, registry).ConfigureAwait(false);
        return read.Refusal ?? ApiResults.Page(
            read.Visible is { } v ? registry.GetTags().Where(t => v.Tags.Contains(t.Id)).ToList() : registry.GetTags(), null);
    }

    private static async Task<IResult> ListTagFamiliesAsync(HttpContext http, string? view, [FromServices] IRegistryReader registry)
    {
        var read = await ReadScopeAsync(http, view, registry).ConfigureAwait(false);
        return read.Refusal ?? ApiResults.Page(
            read.Visible is { } v ? registry.GetTagFamilies().Where(f => v.Families.Contains(f.Id)).ToList() : registry.GetTagFamilies(), null);
    }

    // Names and kinds of fields, never a value: the same for everyone who sees devices or edits the configuration.
    private static async Task<IResult> ListCustomFieldsAsync(HttpContext http, string? target, string? view, [FromServices] IRegistryReader registry)
    {
        var read = await ReadScopeAsync(http, view, registry).ConfigureAwait(false);
        if (read.Refusal is not null)
        {
            return read.Refusal;
        }

        var targets = Enum.GetValues<CustomFieldTarget>().Where(t => target is null || string.Equals(t.ToString(), target, StringComparison.OrdinalIgnoreCase)).ToList();
        return targets.Count == 0
            ? HttpResults.Problem(CommonErrors.ValidationFailed([FieldError.Create("/query/target", CommonErrorCodes.ValueNotAllowed, ("value", target))]))
            : ApiResults.Page(targets.SelectMany(t => registry.GetCustomFields(t).OrderBy(f => f.Key, StringComparer.Ordinal)).ToList(), null);
    }

    private static async Task<IResult> ListServersAsync(HttpContext http, Guid? connection, Guid? location, string? text, string? view,
        [FromServices] IRegistryReader registry)
    {
        var read = await ReadScopeAsync(http, view, registry).ConfigureAwait(false);
        return read.Refusal ?? HttpResults.From(http.Paging(), p =>
        {
            var page = registry.QueryServers(new ServerQuery(connection is { } cid ? ConnectionId.From(cid) : null,
                location is { } lid ? LocationId.From(lid) : null, null, text, read.Visible?.Servers), p.Page);
            return ApiResults.Page(page.Items.Select(s => ServerDto.Of(s, http.CurrentUser().Language)).ToList(), page.NextCursor);
        });
    }

    private static async Task<IResult> GetServerAsync(Guid id, HttpContext http, string? view, [FromServices] IRegistryReader registry)
    {
        var read = await ReadScopeAsync(http, view, registry).ConfigureAwait(false);
        var serverId = ServerId.From(id);
        if (read.Refusal is not null)
        {
            return read.Refusal;
        }

        if (read.Visible is { } v && !v.Servers.Contains(serverId))
        {
            return HttpResults.Problem(RegistryErrors.ServerNotFound(id.ToString()));
        }

        return HttpResults.From(registry.GetServer(serverId),
            s => HttpResults.Versioned(ServerDto.Of(s, http.CurrentUser().Language), s.Version));
    }

    private static async Task<IResult> ListChildrenAsync(Guid id, HttpContext http, string? view, [FromServices] IRegistryReader registry)
    {
        var read = await ReadScopeAsync(http, view, registry).ConfigureAwait(false);
        var deviceId = DeviceId.From(id);
        if (read.Refusal is not null)
        {
            return read.Refusal;
        }

        if ((read.Devices is { } visible && !visible.Contains(deviceId)) || !registry.GetDevice(deviceId).IsSuccess)
        {
            return HttpResults.Problem(RegistryErrors.DeviceNotFound(id.ToString()));
        }

        var children = registry.GetChildren(deviceId).Where(d => read.Devices?.Contains(d.Id) != false);
        return ApiResults.Page(children.Select(d => DeviceDto.Of(d, http.CurrentUser().Language, registry)).ToList(), null);
    }

    private static async Task<IResult> ListLinksAsync(Guid id, HttpContext http, string? view, [FromServices] IRegistryReader registry)
    {
        var read = await ReadScopeAsync(http, view, registry).ConfigureAwait(false);
        var deviceId = DeviceId.From(id);
        if (read.Refusal is not null)
        {
            return read.Refusal;
        }

        if ((read.Devices is { } visible && !visible.Contains(deviceId)) || !registry.GetDevice(deviceId).IsSuccess)
        {
            return HttpResults.Problem(RegistryErrors.DeviceNotFound(id.ToString()));
        }

        var links = registry.GetLinks(deviceId);
        return ApiResults.Page(
            read.Devices is { } set ? links.Where(l => set.Contains(l.From) && set.Contains(l.To)).ToList() : links, null);
    }

    /// <summary>
    /// What a registry read may show (spec REG §11): by default what the operator's rights cover, whatever else the user
    /// holds; with <c>view=configuration</c> everything, for who holds a configuration view permission. Null sets mean
    /// everything.
    /// </summary>
    private static async Task<ReadScope> ReadScopeAsync(HttpContext http, string? view, IRegistryReader registry)
    {
        var user = http.CurrentUser();
        var ct = http.RequestAborted;
        if (view is not null && view != ConfigurationView)
        {
            return new(HttpResults.Problem(CommonErrors.ValidationFailed([FieldError.Create("/query/view", CommonErrorCodes.ValueNotAllowed)])));
        }

        // The answer depends on who asks: nothing on the way keeps it for another user or view.
        http.Response.Headers.CacheControl = "private, no-store";
        var operate = view is null && await user.HasPermissionAsync(PermissionCode.FromTrusted(ViewPermission), ct).ConfigureAwait(false);
        if (!operate && !await HoldsConfigurationViewAsync(user, ct).ConfigureAwait(false))
        {
            return new(HttpResults.Problem(CommonErrors.Forbidden(
                PermissionCode.FromTrusted(view is null ? ViewPermission : ConfigurationViewPermissions[0]))));
        }

        if (view is not null)
        {
            return default;
        }

        var scope = await user.GetVisibleScopeAsync(PermissionCode.FromTrusted(ViewPermission), ct).ConfigureAwait(false);
        if (scope.IsEverything)
        {
            return default;
        }

        var devices = scope.Devices ?? new HashSet<DeviceId>();
        return new(null, devices, RegistryVisibility.Of(registry, devices, scope.Locations ?? new HashSet<LocationId>()));
    }

    private static async Task<bool> HoldsConfigurationViewAsync(ICurrentUser user, CancellationToken ct)
    {
        foreach (var permission in ConfigurationViewPermissions)
        {
            if (await user.HasPermissionAsync(PermissionCode.FromTrusted(permission), ct).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    private readonly record struct ReadScope(IResult? Refusal, IReadOnlySet<DeviceId>? Devices = null, RegistryVisibility? Visible = null);

    private static async Task<IResult> ListDiscoveredAsync(Guid id, string? status, HttpContext http, [FromServices] IInventoryReconciler reconciler)
    {
        DiscoveredStatus? filter = null;
        if (!string.IsNullOrEmpty(status))
        {
            if (!Enum.TryParse<DiscoveredStatus>(status, ignoreCase: true, out var parsed) || int.TryParse(status, out _))
            {
                return HttpResults.Problem(CommonErrors.ValidationFailed([FieldError.Create("/query/status", CommonErrorCodes.ValueNotAllowed)]));
            }

            filter = parsed;
        }

        var items = await reconciler.GetDiscoveredAsync(ConnectionId.From(id), filter, http.RequestAborted).ConfigureAwait(false);
        return ApiResults.Page(items.Select(DiscoveredDto.Of).ToList(), null);
    }

    internal sealed record ImportBody(IReadOnlyList<string>? NativeIds, IReadOnlyDictionary<string, ImportOverridesBody>? Overrides, Guid? DefaultLocation);

    internal sealed record ImportOverridesBody(Kernel.Text.LocalizedName? Name, Guid? LocationId, IReadOnlyList<Guid>? Tags);

    internal sealed record IgnoreBody(IReadOnlyList<string>? NativeIds, bool? Ignored);

    /// <summary>What an import brought in, and what the registry refused.</summary>
    internal sealed record ImportedDto(int Imported, ImportLeftOutDto? LeftOut);

    /// <summary>How many devices were refused, how many were left out because they are under one of those, and the first refused ones.</summary>
    internal sealed record ImportLeftOutDto(int Refused, int Dependent, IReadOnlyList<ImportRefusalDto> First);

    /// <summary>A device that the registry refused, and why.</summary>
    internal sealed record ImportRefusalDto(string NativeId, string Name, ImportReasonDto Reason);

    /// <summary>The key of a text and its arguments.</summary>
    internal sealed record ImportReasonDto(string Key, IReadOnlyDictionary<string, string?> Args);

    /// <summary>How many discovered devices have each status.</summary>
    internal sealed record DiscoveredCountsDto(int New, int Ignored, int Imported);

    private static async Task<IResult> CountDiscoveredAsync(Guid id, HttpContext http, [FromServices] IInventoryReconciler reconciler)
    {
        var counts = await reconciler.CountDiscoveredAsync(ConnectionId.From(id), http.RequestAborted).ConfigureAwait(false);
        return ApiResults.Ok(new DiscoveredCountsDto(counts.GetValueOrDefault(DiscoveredStatus.New), counts.GetValueOrDefault(DiscoveredStatus.Ignored),
            counts.GetValueOrDefault(DiscoveredStatus.Imported)));
    }

    private static async Task<IResult> ImportAsync(Guid id, ImportBody body, HttpContext http, [FromServices] IInventoryReconciler reconciler,
        [FromServices] IRegistryQuickEditRouter? router = null)
    {
        if (body.NativeIds is not { Count: > 0 } ids)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed([FieldError.Create("/nativeIds", CommonErrorCodes.ValueRequired)]));
        }

        var overrides = body.Overrides?.ToDictionary(o => o.Key, o => new ImportOverrides(o.Value.Name,
            o.Value.LocationId is { } l ? LocationId.From(l) : null, o.Value.Tags?.Select(TagId.From).ToList()));
        var request = new ImportRequest(ids, overrides, body.DefaultLocation is { } d ? LocationId.From(d) : null);
        var imported = await reconciler.ImportAsync(ConnectionId.From(id), request, new ChangeContext(http.CurrentUser().UserId, "api", null, null), router, http.RequestAborted)
            .ConfigureAwait(false);
        return HttpResults.From(imported, i => ApiResults.Ok(new ImportedDto(i.Imported, i.LeftOut is { } l
            ? new ImportLeftOutDto(l.Refused, l.Dependent, [.. l.First.Select(r => new ImportRefusalDto(r.NativeId, r.Name, new ImportReasonDto(r.Reason.MessageKey,
                r.Reason.Args.ToDictionary(a => a.Key, a => Convert.ToString(a.Value, CultureInfo.InvariantCulture), StringComparer.Ordinal))))])
            : null)));
    }

    private static async Task<IResult> IgnoreAsync(Guid id, IgnoreBody body, HttpContext http, [FromServices] IInventoryReconciler reconciler, [FromServices] IRegistryReader registry,
        [FromServices] IRegistryWriteAuthorizer? authorizer = null)
    {
        if (body.NativeIds is not { Count: > 0 } ids)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed([FieldError.Create("/nativeIds", CommonErrorCodes.ValueRequired)]));
        }

        if (authorizer is not null)
        {
            // A discovered device has no place yet: it is where its server is.
            var connection = ConnectionId.From(id);
            var servers = registry.QueryServers(new ServerQuery(ConnectionId: connection), new Kernel.Paging.PageRequest(1000)).Items
                .ToDictionary(s => s.NativeId, s => s.LocationId, StringComparer.Ordinal);
            var asked = ids.ToHashSet(StringComparer.Ordinal);
            foreach (var item in (await reconciler.GetDiscoveredAsync(connection, null, http.RequestAborted).ConfigureAwait(false)).Where(i => asked.Contains(i.NativeId)))
            {
                if (!authorizer.MayWriteAt(http.CurrentUser().UserId, servers.TryGetValue(item.ServerNativeId, out var at) ? at : null))
                {
                    return HttpResults.Problem(ForbiddenThere);
                }
            }
        }

        return HttpResults.From(await reconciler.SetIgnoredAsync(ConnectionId.From(id), ids, body.Ignored ?? true, http.RequestAborted).ConfigureAwait(false));
    }

    /// <summary>
    /// The attributes of the device as the patch leaves them, against its type (REG R8), with the paths of the patch: a quick edit checks the document only
    /// when it is published, which would be too late for an answer about a field.
    /// </summary>
    private static Error? InvalidAttributes(Result<Device> found, DevicePatch patch, ITypeCatalog types, IValueValidator values)
    {
        if (!patch.AttributesMerge.IsSpecified || !found.TryGetValue(out var device, out _) || !types.Get(device.Type).TryGetValue(out var type, out _))
        {
            return null;
        }

        var merged = new Dictionary<string, Kernel.Values.WpValue>(device.Attributes, StringComparer.Ordinal);
        foreach (var (key, value) in patch.AttributesMerge.Value!)
        {
            if (value.IsNull)
            {
                merged.Remove(key);
            }
            else
            {
                merged[key] = value;
            }
        }

        return values.ValidateAttributes(type, merged).TryGetValue(out _, out var error) ? null
            : CommonErrors.ValidationFailed(error.FieldErrors.Count == 0
                ? [new FieldError("/attributes", error.Code, error.Args)]
                : [.. error.FieldErrors.Select(f => f with { Path = "/attributes" + f.Path })]);
    }

    /// <summary>The same answer for an object elsewhere and for one that does not exist.</summary>
    private static Error ForbiddenThere => CommonErrors.Forbidden(PermissionCode.FromTrusted(EditPermission));

    private static Error? Merge(Result<DeviceQuery> a, Result<PagingParameters> b)
    {
        var fields = new List<FieldError>();
        if (!a.IsSuccess)
        {
            fields.AddRange(a.Error.FieldErrors);
        }

        if (!b.IsSuccess)
        {
            fields.AddRange(b.Error.FieldErrors);
        }

        return fields.Count > 0 ? CommonErrors.ValidationFailed(fields) : null;
    }

    private static async Task<JsonDocument?> ReadJsonAsync(HttpContext http)
    {
        try
        {
            return await JsonDocument.ParseAsync(http.Request.Body, new JsonDocumentOptions { MaxDepth = ApiJson.MaxDepth }, http.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<T>? Guids<T>(IQueryCollection q, string name, List<FieldError> errors, Func<Guid, T> create)
    {
        if (!q.TryGetValue(name, out var values) || StringValues.IsNullOrEmpty(values))
        {
            return null;
        }

        var list = new List<T>();
        foreach (var part in values.SelectMany(v => (v ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            if (Guid.TryParse(part, out var guid))
            {
                list.Add(create(guid));
            }
            else
            {
                errors.Add(FieldError.Create("/query/" + name, CommonErrorCodes.ValueInvalidFormat, ("expected", "uuid")));
                return null;
            }
        }

        return list;
    }

    private static List<T>? Strings<T>(IQueryCollection q, string name, List<FieldError> errors, Func<string, Result<T>> parse)
    {
        if (!q.TryGetValue(name, out var values) || StringValues.IsNullOrEmpty(values))
        {
            return null;
        }

        var list = new List<T>();
        foreach (var part in values.SelectMany(v => (v ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            if (parse(part).TryGetValue(out var value, out _))
            {
                list.Add(value);
            }
            else
            {
                errors.Add(FieldError.Create("/query/" + name, CommonErrorCodes.ValueInvalidFormat));
                return null;
            }
        }

        return list;
    }

    private static bool? Bool(IQueryCollection q, string name, List<FieldError> errors)
    {
        if (!q.TryGetValue(name, out var values) || StringValues.IsNullOrEmpty(values))
        {
            return null;
        }

        if (bool.TryParse(values.ToString(), out var b))
        {
            return b;
        }

        errors.Add(FieldError.Create("/query/" + name, CommonErrorCodes.ValueInvalidFormat, ("expected", "boolean")));
        return null;
    }
}
