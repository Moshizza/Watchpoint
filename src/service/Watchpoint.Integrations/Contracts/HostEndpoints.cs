using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Integrations.Contracts;

/// <summary>
/// The host endpoints (IHO §7): the integration hosts with their state, resources and connections, their timeline, restart, and
/// their settings. Deleting remote hosts and pairing codes come with remote hosts (T4.02).
/// </summary>
public static class HostEndpoints
{
    /// <summary>Maps <c>/api/v1/hosts</c>.</summary>
    /// <param name="endpoints">The route builder.</param>
    /// <returns><paramref name="endpoints"/>.</returns>
    public static IEndpointRouteBuilder MapHostEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var group = endpoints.MapGroup("/api/v1/hosts").WithTags("Hosts");
        var view = group.MapGroup(string.Empty).RequirePermission(ConnectionEndpoints.ViewPermission);
        view.MapGet(string.Empty, (IHostRegistry registry) => ApiResults.Items(registry.All.Select(HostDto.Of))).Produces<ItemsDto<HostDto>>().WithName("Hosts_ListHosts").WithSummary("Integration hosts with state, resources and connections");
        view.MapGet("{id:guid}", (Guid id, IHostRegistry registry) => Reply(registry.Get(HostIdOf(id)))).Produces<HostDto>().WithName("Hosts_GetHost").WithSummary("Integration host");
        view.MapGet("{id:guid}/timeline", async (Guid id, string? from, string? to, IHostRegistry registry, TimeProvider time, CancellationToken ct) =>
        {
            var until = Time(to) ?? time.GetUtcNow().AddSeconds(1);
            var since = Time(from) ?? until.AddDays(-1);
            if (!(await registry.TimelineAsync(HostIdOf(id), since, until, ct).ConfigureAwait(false)).TryGetValue(out var entries, out var error))
            {
                return EndpointResults.Problem(error);
            }

            return ApiResults.Items(entries.Select(HostTimelineDto.Of));
        }).Produces<ItemsDto<HostTimelineDto>>().WithName("Hosts_ListHostTimeline").WithSummary("Integration host timeline: starts, crashes, link drops");

        // Changes: configuration permissions, desktop client only (API §5.3).
        var edit = group.MapGroup(string.Empty).RequirePermission(ConnectionEndpoints.EditPermission).ConfigurationEndpoint();
        var operate = group.MapGroup(string.Empty).RequirePermission(ConnectionEndpoints.OperatePermission).ConfigurationEndpoint();
        operate.MapPost("{id:guid}/restart", async (Guid id, HttpContext http, IHostRegistry registry, CancellationToken ct) =>
        {
            var restarted = await registry.RestartAsync(HostIdOf(id), http.CurrentUser().UserId, ct).ConfigureAwait(false);
            return restarted.IsSuccess ? Reply(registry.Get(HostIdOf(id)), StatusCodes.Status202Accepted) : EndpointResults.Problem(restarted.Error);
        }).Produces<HostDto>(StatusCodes.Status202Accepted).WithName("Hosts_RestartHost").WithSummary("Restart an integration host");
        edit.MapPatch("{id:guid}", UpdateAsync).Versioned().Produces<HostDto>().WithName("Hosts_UpdateHost").WithSummary("Update an integration host: name, enabled, backup host (If-Match)");
        edit.MapDelete("{id:guid}", async (Guid id, HttpContext http, IHostRegistry registry, CancellationToken ct) =>
        {
            var deleted = await registry.DeleteAsync(HostIdOf(id), http.CurrentUser().UserId, ct).ConfigureAwait(false);
            return deleted.IsSuccess ? Results.NoContent() : EndpointResults.Problem(deleted.Error);
        }).Produces(StatusCodes.Status204NoContent).WithName("Hosts_DeleteHost").WithSummary("Delete a remote integration host: refused while in use; revokes its certificate");
        edit.MapPost("pairing-codes", CreatePairingCodeAsync).Produces<PairingCodeDto>(StatusCodes.Status201Created).WithName("Hosts_CreatePairingCode")
            .WithSummary("Create a remote host pairing code (shown once; 15 min, single use)");

        // The remote host has no certificate yet: anonymous, rate limited per address and per code (IHO §8).
        group.MapPost("pair", PairAsync).AllowAnonymous().Produces<HostPairedDto>().WithName("Hosts_Pair").WithSummary("Pair a remote integration host with a pairing code and a CSR");
        return endpoints;
    }

    private const int MaxPairBodyBytes = 16 * 1024;

    private static async Task<IResult> CreatePairingCodeAsync(HttpRequest request, IServiceProvider services, CancellationToken ct)
    {
        if (services.GetService(typeof(Internal.Hosting.RemoteHostPairing)) is not Internal.Hosting.RemoteHostPairing pairing)
        {
            return EndpointResults.Problem(CommonErrors.Unavailable("remoteHosts"));
        }

        using var body = await ReadBodyAsync(request, MaxPairBodyBytes, allowEmpty: true, ct).ConfigureAwait(false);
        if (body is null)
        {
            return InvalidBody();
        }

        var fields = new List<FieldError>();
        LocalizedName? name = null;
        string? machine = null;
        if (body.RootElement.ValueKind == JsonValueKind.Object)
        {
            if (body.RootElement.TryGetProperty("name", out var nameElement) && nameElement.ValueKind != JsonValueKind.Null && (name = NameOf(nameElement)) is null)
            {
                fields.Add(CommonErrors.InvalidFormatAt("/name", "string or { default, translations }"));
            }

            if (body.RootElement.TryGetProperty("expectedMachine", out var machineElement) && machineElement.ValueKind != JsonValueKind.Null)
            {
                if (machineElement.ValueKind == JsonValueKind.String)
                {
                    machine = machineElement.GetString();
                }
                else
                {
                    fields.Add(CommonErrors.InvalidFormatAt("/expectedMachine", "string"));
                }
            }
        }

        if (fields.Count > 0)
        {
            return EndpointResults.Problem(CommonErrors.ValidationFailed(fields));
        }

        if (!(await pairing.CreateCodeAsync(name, machine, request.HttpContext.CurrentUser().UserId, ct).ConfigureAwait(false)).TryGetValue(out var created, out var error))
        {
            return EndpointResults.Problem(error);
        }

        return EndpointResults.Json(StatusCodes.Status201Created, new PairingCodeDto(created.Code, created.HostId.Value, created.ExpiresAt));
    }

    private static async Task<IResult> PairAsync(HttpRequest request, IServiceProvider services, CancellationToken ct)
    {
        if (services.GetService(typeof(Internal.Hosting.RemoteHostPairing)) is not Internal.Hosting.RemoteHostPairing pairing)
        {
            return EndpointResults.Problem(CommonErrors.Unavailable("remoteHosts"));
        }

        using var body = await ReadBodyAsync(request, MaxPairBodyBytes, allowEmpty: false, ct).ConfigureAwait(false);
        if (body is null || body.RootElement.ValueKind != JsonValueKind.Object)
        {
            return InvalidBody();
        }

        var root = body.RootElement;
        var pair = new Internal.Hosting.PairRequest(Text(root, "code"), Text(root, "csr"), Text(root, "machine"), Text(root, "os"), Text(root, "arch"), Text(root, "hostVersion"));
        if (!(await pairing.PairAsync(pair, request.HttpContext.Connection.RemoteIpAddress, ct).ConfigureAwait(false)).TryGetValue(out var paired, out var error))
        {
            if (error.Code.Value == Hosting.Contracts.HostingErrors.PairingRateLimited && error.Args.TryGetValue("retryAfter", out var after))
            {
                request.HttpContext.Response.Headers.RetryAfter = Convert.ToString(after, CultureInfo.InvariantCulture);
            }

            return EndpointResults.Problem(error);
        }

        return ApiResults.Ok(new HostPairedDto(paired.HostId.Value, paired.CertificatePem, paired.CaCertificatePem, paired.Addresses));
    }

    private static string? Text(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>Reads a JSON body of at most <paramref name="maxBytes"/>; <see langword="null"/> when larger or not JSON.</summary>
    private static async Task<JsonDocument?> ReadBodyAsync(HttpRequest request, int maxBytes, bool allowEmpty, CancellationToken ct)
    {
        if (request.ContentLength > maxBytes)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        if (buffer.Length == 0)
        {
            return allowEmpty ? JsonDocument.Parse("{}") : null;
        }

        try
        {
            return JsonDocument.Parse(buffer.ToArray());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<IResult> UpdateAsync(Guid id, HttpRequest request, IHostRegistry registry, CancellationToken ct)
    {
        var hostId = HostIdOf(id);
        if (!registry.Get(hostId).TryGetValue(out var current, out var error))
        {
            return EndpointResults.Problem(error);
        }

        // If-Match is required and parsed by the API framework (Versioned).
        var expected = request.HttpContext.ExpectedVersion();
        JsonDocument body;
        try
        {
            body = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return InvalidBody();
        }

        using (body)
        {
            var root = body.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return InvalidBody();
            }

            var fields = new List<FieldError>();
            LocalizedName? name = null;
            if (root.TryGetProperty("name", out var nameElement) && (name = NameOf(nameElement)) is null)
            {
                fields.Add(CommonErrors.InvalidFormatAt("/name", "string or { default, translations }"));
            }

            bool? enabled = null;
            if (root.TryGetProperty("enabled", out var enabledElement))
            {
                if (enabledElement.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    enabled = enabledElement.GetBoolean();
                }
                else
                {
                    fields.Add(CommonErrors.InvalidFormatAt("/enabled", "boolean"));
                }
            }

            var update = new HostUpdate(name, enabled);
            if (root.TryGetProperty("backupHost", out var backupElement))
            {
                if (current.Kind != HostKind.Remote)
                {
                    // A backup host is for remote hosts (IHO §9).
                    fields.Add(CommonErrors.InvalidFormatAt("/backupHost", "absent for an isolated host"));
                }
                else if (backupElement.ValueKind == JsonValueKind.Null)
                {
                    update = update with { ChangesBackupHost = true, BackupHost = null };
                }
                else if (backupElement.ValueKind == JsonValueKind.String && Guid.TryParse(backupElement.GetString(), out var backup) && backup != Guid.Empty)
                {
                    update = update with { ChangesBackupHost = true, BackupHost = HostId.From(backup) };
                }
                else
                {
                    fields.Add(CommonErrors.InvalidFormatAt("/backupHost", "host id or null"));
                }
            }

            if (fields.Count > 0)
            {
                return EndpointResults.Problem(CommonErrors.ValidationFailed(fields));
            }

            return Reply(await registry.UpdateAsync(hostId, update, expected, request.HttpContext.CurrentUser().UserId, ct).ConfigureAwait(false));
        }
    }

    private static HostId HostIdOf(Guid id) => id == Guid.Empty ? default : HostId.From(id);

    private static IResult Reply(Result<HostInfo> result, int status = StatusCodes.Status200OK) =>
        result.TryGetValue(out var host, out var error) ? EndpointResults.Json(status, HostDto.Of(host)) : EndpointResults.Problem(error);

    private static IResult InvalidBody() =>
        EndpointResults.Problem(CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt(string.Empty, "JSON object")]));

    private static LocalizedName? NameOf(JsonElement name)
    {
        if (name.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(name.GetString()))
        {
            return LocalizedName.Of(name.GetString()!.Trim());
        }

        if (name.ValueKind == JsonValueKind.Object && name.TryGetProperty("default", out var d) && d.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(d.GetString()))
        {
            var translations = name.TryGetProperty("translations", out var t) && t.ValueKind == JsonValueKind.Object
                ? t.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal)
                : [];
            return new LocalizedName(d.GetString()!.Trim(), translations);
        }

        return null;
    }

    private static DateTimeOffset? Time(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value) ? value : null;
}
