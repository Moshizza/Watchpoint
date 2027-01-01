using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Api;
using Watchpoint.Health.Internal.Bundle;
using Watchpoint.Health.Internal.History;
using Watchpoint.Health.Internal.Thresholds;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Health;

/// <summary>REST endpoints of the health module (spec HLT §8, §9).</summary>
public static class HealthEndpoints
{
    /// <summary>The job kind of a bundle build.</summary>
    public const string BundleJobKind = "health.bundle";

    /// <summary>Maps <c>/api/v1/health</c>.</summary>
    /// <param name="endpoints">The route builder.</param>
    /// <returns>The same builder.</returns>
    public static IEndpointRouteBuilder MapHealthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var api = endpoints.MapGroup("/api/v1/health").WithTags("Health");

        endpoints.MapGet("/api/v1/health", async (HttpContext http, [FromServices] HealthService service) =>
            {
                var now = service.Snapshot();
                return ApiResults.Ok(now with { Items = await LicenceTerm.ForAsync(now.Items, http.CurrentUser(), http.RequestAborted).ConfigureAwait(false) });
            })
            .WithTags("Health").RequirePermission(HealthPermissions.View).OperationRead().Produces<HealthSnapshot>().WithName("Health_Get").WithSummary("Current cluster snapshot");

        // The item id is a query parameter: ids hold paths and names with "/", which a route segment cannot carry.
        api.MapGet("/history", async (string item, DateTimeOffset? from, DateTimeOffset? to, HttpContext http, [FromServices] HealthService service) =>
            HttpResults.From(await service.HistoryAsync(item, from, to, http.RequestAborted).ConfigureAwait(false),
                rows => ApiResults.Ok(new ItemHistoryDto(item, (int)HealthHistory.Bucket.TotalMinutes, [.. rows.Select(HistoryPointDto.Of)]))))
            .RequirePermission(HealthPermissions.View).OperationRead().Produces<ItemHistoryDto>().WithName("Health_ItemHistory").WithSummary("Five-minute series of an item");

        api.MapGet("/recommendations", ([FromServices] HealthService service) => ApiResults.Items(service.Recommendations))
            .RequirePermission(HealthPermissions.View).Produces<ItemsDto<Recommendation>>().WithName("Health_Recommendations").WithSummary("Capacity advisor");

        api.MapGet("/thresholds", ([FromServices] HealthThresholdsStore store) =>
        {
            var latest = store.Latest;
            return HttpResults.Versioned(ThresholdsDto.Of(latest.Document), latest.Version);
        }).RequirePermission(HealthPermissions.ConfigureThresholds).Produces<ThresholdsDto>().WithName("Health_GetThresholds").WithSummary("Thresholds document");

        api.MapPut("/thresholds", async (ThresholdsBody body, HttpContext http, [FromServices] HealthThresholdsStore store, [FromServices] IUserDirectory users) =>
        {
            if (!body.ToDocument().TryGetValue(out var document, out var error))
            {
                return HttpResults.Problem(error);
            }

            var user = http.CurrentUser().UserId;
            return HttpResults.From(await store.SaveAsync(document, http.ExpectedVersion(), user.Value, NameOf(users, user), http.RequestAborted).ConfigureAwait(false),
                saved => HttpResults.Versioned(ThresholdsDto.Of(saved.Document), saved.Version));
        }).RequirePermission(HealthPermissions.ConfigureThresholds).ConfigurationEndpoint().Versioned().Produces<ThresholdsDto>().WithName("Health_PutThresholds").WithSummary("Replaces the thresholds document");

        api.MapPost("/log-replacements/{stream}/acknowledge", async (string stream, AcknowledgeReplacementBody body, HttpContext http,
            [FromServices] IEnumerable<IEventLogHealthSource> sources, [FromServices] IAuditSink audit, [FromServices] IUserDirectory users) =>
        {
            var user = http.CurrentUser().UserId;
            foreach (var source in sources)
            {
                if (await source.AcknowledgeReplacedAsync(stream, body.Generation, user.ToString(), http.RequestAborted).ConfigureAwait(false))
                {
                    // Somebody says to know that records may be missing: that is kept.
                    await audit.WriteAsync(new AuditRecord(new AuditAction("health.eventLogLossAcknowledged"), AuditOutcome.Success,
                        AuditActor.User(user.Value, NameOf(users, user)), [new AuditObjectRef("eventLog.stream", null, stream)], null,
                        JsonSerializer.SerializeToElement(new { stream, generation = body.Generation }, ApiJson.Options)), http.RequestAborted).ConfigureAwait(false);
                    return Results.NoContent();
                }
            }

            return HttpResults.Problem(HealthErrors.LogReplacementNotFound(stream));
        }).RequirePermission(HealthPermissions.ConfigureThresholds).ConfigurationEndpoint().Produces(StatusCodes.Status204NoContent).WithName("Health_AcknowledgeLogReplacement")
            .WithSummary("Acknowledges that the event log was lost or restored");

        api.MapPost("/bundles", async (BundleBody body, HttpContext http, [FromServices] DiagnosticBundleBuilder bundles) =>
            HttpResults.From(await bundles.PreviewAsync(body.ToRequest(), http.CurrentUser().UserId.Value, http.RequestAborted).ConfigureAwait(false), ApiResults.Ok))
            .RequirePermission(HealthPermissions.ExportDiagnostics).Produces<BundlePreview>().WithName("Health_PreviewBundle").WithSummary("Lists the contents of a diagnostic bundle (step 1)");

        api.MapPost("/bundles/{id:guid}/confirm", (Guid id, HttpContext http, [FromServices] DiagnosticBundleBuilder bundles, [FromServices] IJobRegistry jobs,
            [FromServices] IUserDirectory users) =>
        {
            var user = http.CurrentUser().UserId;
            var name = NameOf(users, user);
            return ApiResults.Accepted(jobs.Start(BundleJobKind, user, async (progress, ct) =>
            {
                var built = await bundles.BuildAsync(id, user.Value, name, ct).ConfigureAwait(false);
                return built.TryGetValue(out var info, out var error)
                    ? Result.Success<JsonElement?>(JsonSerializer.SerializeToElement(info, ApiJson.Options))
                    : Result.Failure<JsonElement?>(error);
            }));
        }).RequirePermission(HealthPermissions.ExportDiagnostics).AnswersJob().WithName("Health_BuildBundle").WithSummary("Builds a previewed bundle (job)");

        api.MapGet("/bundles/{id:guid}", async (Guid id, HttpContext http, [FromServices] DiagnosticBundleBuilder bundles) =>
            await bundles.FindAsync(id, http.RequestAborted).ConfigureAwait(false) is { } info
                ? ApiResults.Ok(info)
                : HttpResults.Problem(HealthErrors.BundleNotFound(id)))
            .RequirePermission(HealthPermissions.ExportDiagnostics).Produces<BundleInfo>().WithName("Health_GetBundle").WithSummary("A built bundle");

        api.MapGet("/bundles/{id:guid}/download", (Guid id, [FromServices] DiagnosticBundleBuilder bundles) =>
            bundles.Open(id) is { } zip
                ? Results.File(zip, "application/zip", $"watchpoint-diagnostics-{id:N}.zip")
                : HttpResults.Problem(HealthErrors.BundleNotFound(id)))
            .RequirePermission(HealthPermissions.ExportDiagnostics).WithName("Health_DownloadBundle").WithSummary("Downloads a built bundle");

        return endpoints;
    }

    private static string NameOf(IUserDirectory users, UserId user) =>
        users.Get(user).TryGetValue(out var found, out _) ? found.DisplayName : user.ToString();

    /// <summary>What the operator acknowledges.</summary>
    /// <param name="Generation">The generation shown by the health item.</param>
    internal sealed record AcknowledgeReplacementBody(int Generation);

    /// <summary>The series of an item.</summary>
    /// <param name="Item">The item.</param>
    /// <param name="BucketMinutes">How far the points are apart.</param>
    /// <param name="Points">The points.</param>
    internal sealed record ItemHistoryDto(string Item, int BucketMinutes, IReadOnlyList<HistoryPointDto> Points);

    /// <summary>One five-minute point.</summary>
    /// <param name="Node">The node.</param>
    /// <param name="Metric">The metric.</param>
    /// <param name="At">The bucket start.</param>
    /// <param name="Min">The minimum.</param>
    /// <param name="Avg">The average.</param>
    /// <param name="Max">The maximum.</param>
    internal sealed record HistoryPointDto(Guid Node, string Metric, DateTimeOffset At, decimal Min, decimal Avg, decimal Max)
    {
        internal static HistoryPointDto Of(MetricAggregate row) => new(row.NodeId, row.Metric, row.Bucket, row.Min, row.Avg, row.Max);
    }

    /// <summary>A threshold as the API shows it.</summary>
    /// <param name="Metric">The metric key.</param>
    /// <param name="Direction"><c>above</c> or <c>below</c>.</param>
    /// <param name="Warning">The warning threshold.</param>
    /// <param name="Error">The error threshold.</param>
    /// <param name="SustainSeconds">How long a breach lasts before it counts (0: immediate).</param>
    /// <param name="Unit">The unit of the thresholds, null for a count; only answered, ignored when written.</param>
    internal sealed record ThresholdDto(string Metric, string Direction, decimal? Warning, decimal? Error, int SustainSeconds, string? Unit = null)
    {
        internal static ThresholdDto Of(ThresholdRule rule) =>
            new(rule.Metric, rule.Direction == ThresholdDirection.Above ? "above" : "below", rule.Warning, rule.Error, (int)rule.Sustain.TotalSeconds,
                DefaultThresholds.Units.GetValueOrDefault(rule.Metric));
    }

    /// <summary>The thresholds document: the site's overrides and the defaults they replace.</summary>
    /// <param name="Rules">The overrides.</param>
    /// <param name="Defaults">The defaults (spec HLT §5).</param>
    internal sealed record ThresholdsDto(IReadOnlyList<ThresholdDto> Rules, IReadOnlyList<ThresholdDto> Defaults)
    {
        internal static ThresholdsDto Of(HealthThresholds document) => new([.. document.Rules.Select(ThresholdDto.Of)], [.. DefaultThresholds.Rules.Values.Select(ThresholdDto.Of)]);
    }

    /// <summary>The body of <c>PUT /health/thresholds</c>.</summary>
    /// <param name="Rules">The overrides.</param>
    internal sealed record ThresholdsBody(IReadOnlyList<ThresholdDto>? Rules)
    {
        internal Result<HealthThresholds> ToDocument()
        {
            var rules = new List<ThresholdRule>();
            var problems = new List<FieldError>();
            foreach (var (rule, i) in (Rules ?? []).Select((r, i) => (r, i)))
            {
                ThresholdDirection? direction = rule.Direction switch { "above" => ThresholdDirection.Above, "below" => ThresholdDirection.Below, _ => null };
                if (direction is null)
                {
                    problems.Add(FieldError.Create($"/rules/{i}/direction", CommonErrorCodes.ValueNotAllowed, ("allowed", "above,below")));
                    continue;
                }

                rules.Add(new ThresholdRule(rule.Metric, direction.Value, rule.Warning, rule.Error, TimeSpan.FromSeconds(rule.SustainSeconds)));
            }

            return problems.Count > 0 ? HealthErrors.ThresholdsInvalid(problems) : new HealthThresholds(rules);
        }
    }

    /// <summary>The body of <c>POST /health/bundles</c>.</summary>
    /// <param name="Include">The parts.</param>
    /// <param name="From">The start of the logs and history.</param>
    /// <param name="To">The end.</param>
    /// <param name="RedactIps">Whether IP addresses are hashed too.</param>
    internal sealed record BundleBody(IReadOnlyList<string>? Include, DateTimeOffset From, DateTimeOffset To, bool RedactIps = false)
    {
        internal BundleRequest ToRequest() => new(Include ?? [], From, To, RedactIps);
    }
}
