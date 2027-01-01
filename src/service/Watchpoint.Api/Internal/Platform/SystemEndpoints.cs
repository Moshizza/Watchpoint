using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Watchpoint.Api.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Text;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Api.Internal.Platform;

/// <summary>System and job endpoints owned by the API (spec API §6).</summary>
internal static class SystemEndpoints
{
    public const string ApiVersion = "1.0";

    public const int LiveProtocol = 1;

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var system = endpoints.MapGroup("/api/v1/system").WithTags("System");
        system.MapGet("/info", Info).AllowAnonymous().Produces<SystemInfoDto>().WithName("System_GetInfo").WithSummary("Product, version and node facts");
        system.MapGet("/ca", Ca).AllowAnonymous().Produces<CaDto>().WithName("System_GetCa").WithSummary("Site CA certificate (PEM) and SHA-256 fingerprint");
        system.MapGet("/nodes", Nodes).RequireAuthentication().Produces<IReadOnlyList<NodeDto>>().WithName("System_ListNodes").WithSummary("Nodes of the site for client failover");

        var jobs = endpoints.MapGroup("/api/v1/jobs").WithTags("Jobs");
        jobs.MapGet("/{id:guid}", GetJob).RequireAuthentication().Produces<JobDto>().WithName("Jobs_GetJob").WithSummary("Job status, progress and result");
        jobs.MapDelete("/{id:guid}", CancelJob).RequireAuthentication().Produces<JobDto>().WithName("Jobs_CancelJob").WithSummary("Cancel a running job");
    }

    private static IResult Info(SystemInfo info, IServiceProvider services, TimeProvider time) => Results.Json(new SystemInfoDto(
        "Watchpoint", info.Version, ApiVersion, LiveProtocol, services.GetService<ISiteNameProvider>()?.GetSiteName(),
        info.NodeId, info.NodeName, info.Environment, info.Features, SupportedCultures.All, time.GetUtcNow(), info.DesktopSignInPort,
        services.GetService<WebAccess>()?.Options.SsoOnly is true ? true : null,
        services.GetService<ISiteAppearanceProvider>()?.GetAppearance() is { } look ? new AppearanceDto(look.Skin, look.Colours) : null), ApiJson.Options);

    private static IResult Ca(IServiceProvider services)
    {
        if (services.GetService<ISiteCertificateService>() is not { } certificates)
        {
            return HttpResults.Problem(Kernel.Results.CommonErrors.Unavailable("certificates"));
        }

        // The service owns the certificate (shared instance): never dispose it here.
        var ca = certificates.GetCaCertificate();
        return Results.Json(new CaDto(ca.ExportCertificatePem(), certificates.GetCaFingerprintSha256()), ApiJson.Options);
    }

    private static IResult Nodes(SystemInfo info) =>
        Results.Json(new[] { new NodeDto(info.NodeId, info.NodeName, info.Urls) }, ApiJson.Options);

    private static IResult GetJob(Guid id, HttpContext context, IJobRegistry jobs) =>
        Visible(jobs.Find(id), context.CurrentUser()) is { } job
            ? Results.Json(JobDto.Of(job), ApiJson.Options)
            : HttpResults.Problem(ApiErrors.JobNotFound(id.ToString()));

    private static IResult CancelJob(Guid id, HttpContext context, IJobRegistry jobs)
    {
        if (Visible(jobs.Find(id), context.CurrentUser()) is null)
        {
            return HttpResults.Problem(ApiErrors.JobNotFound(id.ToString()));
        }

        jobs.Cancel(id);
        return Results.Json(JobDto.Of(jobs.Find(id)!), ApiJson.Options);
    }

    private static JobInfo? Visible(JobInfo? job, ICurrentUser user) =>
        job is not null && (job.Owner == user.UserId || user.IsAdministrator) ? job : null;

    internal sealed record SystemInfoDto(string Product, string Version, string ApiVersion, int LiveProtocol, string? SiteName, Guid NodeId,
        string NodeName, string Environment, IReadOnlyList<string> Features, IReadOnlyList<string> SupportedCultures, DateTimeOffset Time,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? DesktopSignInPort = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? WebSsoOnly = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] AppearanceDto? Appearance = null);

    internal sealed record AppearanceDto(string Skin,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? Colours = null);

    internal sealed record CaDto(string Pem, string FingerprintSha256);

    internal sealed record NodeDto(Guid Id, string Name, IReadOnlyList<string> Urls);
}

/// <summary>JSON shape of a job (spec API §5.6).</summary>
internal sealed record JobDto(Guid JobId, string Kind, string Status, int Progress, string? ProgressMessageKey, JsonElement? Result,
    JobErrorDto? Error, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt)
{
    public static JobDto Of(JobInfo job) => new(job.Id, job.Kind, JsonNamingPolicy.CamelCase.ConvertName(job.Status.ToString()), job.Progress,
        job.ProgressMessageKey, job.Result, job.Error is { } e ? new JobErrorDto(e.Code.Value, e.MessageKey, e.Args) : null, job.StartedAt, job.FinishedAt);
}

/// <summary>The error of a failed job.</summary>
internal sealed record JobErrorDto(string Code, string MessageKey, IReadOnlyDictionary<string, object?> Args);
