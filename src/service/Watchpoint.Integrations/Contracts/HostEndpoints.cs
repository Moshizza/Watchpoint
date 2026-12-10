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
        view.MapGet(string.Empty, (IHostRegistry registry) => EndpointResults.Json(StatusCodes.Status200OK, writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartArray("items");
            foreach (var host in registry.All)
            {
                Write(writer, host);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        })).WithName("Hosts_ListHosts").WithSummary("Integration hosts with state, resources and connections");
        view.MapGet("{id:guid}", (Guid id, IHostRegistry registry) => Reply(registry.Get(HostIdOf(id)))).WithName("Hosts_GetHost").WithSummary("Integration host");
        view.MapGet("{id:guid}/timeline", async (Guid id, string? from, string? to, IHostRegistry registry, TimeProvider time, CancellationToken ct) =>
        {
            var until = Time(to) ?? time.GetUtcNow().AddSeconds(1);
            var since = Time(from) ?? until.AddDays(-1);
            if (!(await registry.TimelineAsync(HostIdOf(id), since, until, ct).ConfigureAwait(false)).TryGetValue(out var entries, out var error))
            {
                return EndpointResults.Problem(error);
            }

            return EndpointResults.Json(StatusCodes.Status200OK, writer =>
            {
                writer.WriteStartObject();
                writer.WriteStartArray("items");
                foreach (var entry in entries)
                {
                    writer.WriteStartObject();
                    writer.WriteString("at", entry.At.UtcDateTime);
                    writer.WriteString("kind", entry.Kind);
                    writer.WriteString("detail", entry.Detail);
                    if (entry.ExitCode is { } code)
                    {
                        writer.WriteNumber("exitCode", code);
                    }

                    if (entry.StderrTail.Count > 0)
                    {
                        writer.WriteStartArray("stderrTail");
                        foreach (var line in entry.StderrTail)
                        {
                            writer.WriteStringValue(line);
                        }

                        writer.WriteEndArray();
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            });
        }).WithName("Hosts_ListHostTimeline").WithSummary("Integration host timeline: starts, crashes, link drops");

        // Changes: configuration permissions, desktop client only (API §5.3).
        var edit = group.MapGroup(string.Empty).RequirePermission(ConnectionEndpoints.EditPermission).ConfigurationEndpoint();
        var operate = group.MapGroup(string.Empty).RequirePermission(ConnectionEndpoints.OperatePermission).ConfigurationEndpoint();
        operate.MapPost("{id:guid}/restart", async (Guid id, HttpContext http, IHostRegistry registry, CancellationToken ct) =>
        {
            var restarted = await registry.RestartAsync(HostIdOf(id), http.CurrentUser().UserId, ct).ConfigureAwait(false);
            return restarted.IsSuccess ? Reply(registry.Get(HostIdOf(id)), StatusCodes.Status202Accepted) : EndpointResults.Problem(restarted.Error);
        }).WithName("Hosts_RestartHost").WithSummary("Restart an integration host");
        edit.MapPatch("{id:guid}", UpdateAsync).Versioned().WithName("Hosts_UpdateHost").WithSummary("Update an integration host: name, enabled (If-Match)");
        return endpoints;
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

            if (root.TryGetProperty("backupHost", out _) && current.Kind != HostKind.Remote)
            {
                // A backup host is for remote hosts (IHO §9, T4.02).
                fields.Add(CommonErrors.InvalidFormatAt("/backupHost", "absent for an isolated host"));
            }

            if (fields.Count > 0)
            {
                return EndpointResults.Problem(CommonErrors.ValidationFailed(fields));
            }

            return Reply(await registry.UpdateAsync(hostId, new HostUpdate(name, enabled), expected, request.HttpContext.CurrentUser().UserId, ct).ConfigureAwait(false));
        }
    }

    private static HostId HostIdOf(Guid id) => id == Guid.Empty ? default : HostId.From(id);

    private static IResult Reply(Result<HostInfo> result, int status = StatusCodes.Status200OK) =>
        result.TryGetValue(out var host, out var error) ? EndpointResults.Json(status, writer => Write(writer, host)) : EndpointResults.Problem(error);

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

    private static void Write(Utf8JsonWriter writer, HostInfo host)
    {
        writer.WriteStartObject();
        writer.WriteString("id", host.Id.Value.ToString("D"));
        writer.WriteString("kind", JsonNamingPolicy.CamelCase.ConvertName(host.Kind.ToString()));
        writer.WriteStartObject("name");
        writer.WriteString("default", host.Name.Default);
        writer.WriteStartObject("translations");
        foreach (var (culture, text) in host.Name.Translations)
        {
            writer.WriteString(culture, text);
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteString("state", JsonNamingPolicy.CamelCase.ConvertName(host.State.ToString()));
        writer.WriteBoolean("enabled", host.Enabled);
        WriteOptional(writer, "hostVersion", host.Version);
        WriteOptional(writer, "os", host.Os);
        WriteOptional(writer, "arch", host.Arch);
        WriteOptional(writer, "machine", host.Machine);
        WriteOptional(writer, "isolationGroupKey", host.IsolationGroupKey);
        WriteOptional(writer, "backupHost", host.BackupHost?.Value.ToString("D"));
        if (host.LastSeen is { } seen)
        {
            writer.WriteString("lastSeen", seen.UtcDateTime);
        }
        else
        {
            writer.WriteNull("lastSeen");
        }

        writer.WriteNumber("restarts", host.Restarts);
        writer.WriteStartArray("connections");
        foreach (var connection in host.Connections)
        {
            writer.WriteStringValue(connection.Value.ToString("D"));
        }

        writer.WriteEndArray();
        if (host.Resources is { } resources)
        {
            writer.WriteStartObject("resources");
            writer.WriteNumber("cpuPercent", resources.CpuPercent);
            writer.WriteNumber("workingSetBytes", resources.WorkingSetBytes);
            writer.WriteNumber("managedBytes", resources.ManagedBytes);
            writer.WriteNumber("threads", resources.Threads);
            writer.WriteNumber("bufferedObservations", resources.BufferedObservations);
            writer.WriteNumber("memoryLimitMb", resources.MemoryLimitMb);
            writer.WriteString("limiter", resources.Limiter);
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNull("resources");
        }

        writer.WriteNumber("version", host.RowVersion);
        writer.WriteEndObject();
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, value);
        }
    }
}
