using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Api.Contracts;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Activation;
using Watchpoint.Licensing.Internal.Footprints;
using Watchpoint.Licensing.Internal.Notices;
using Watchpoint.Licensing.Internal.Portal;
using Watchpoint.Licensing.Internal.Requests;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Licensing.Internal.UsageCalculation;
using Watchpoint.Licensing.Internal.Validation;

namespace Watchpoint.Licensing;

/// <summary>The import of a licence: the text of the <c>.wplic</c> file and a step-up proof.</summary>
public sealed record ImportLicenceBody(string? Licence, string? StepUpToken);

/// <summary>What a licence request asks for; the country is its two-letter code.</summary>
public sealed record LicenceRequestBody(RequestKind Kind, string? ActivationCode, string? Message, string? Country);

/// <summary>A request with the very text that leaves the site.</summary>
public sealed record LicenceRequestDto(Guid Id, RequestKind Kind, string Document, string Sha256, string Status, DateTimeOffset CreatedAt, IReadOnlyList<WeakNodeDto> WeakNodes);

/// <summary>A node with fewer than five hardware parts, and no key in a chip that it goes by instead.</summary>
public sealed record WeakNodeDto(string NodeId, string Name, IReadOnlyList<FootprintComponentKind> Missing);

/// <summary>One line of the request history.</summary>
public sealed record LicenceRequestSummaryDto(Guid Id, RequestKind Kind, string Status, DateTimeOffset CreatedAt, Guid CreatedBy, string? Message);

/// <summary>The request history, newest first; whether requests can go online, and whether this node has a key in its chip that a licence can name.</summary>
public sealed record LicenceRequestListDto(IReadOnlyList<LicenceRequestSummaryDto> Items, bool Online, ChipState Chip);

/// <summary>Sends a previewed request: its SHA-256 and a step-up proof.</summary>
public sealed record SubmitRequestBody(string? Sha256, string? StepUpToken);

/// <summary>One issue of the licence status.</summary>
public sealed record LicenceIssueDto(LicenceIssueKind Kind, DateTimeOffset Since, DateTimeOffset? GraceUntil, IReadOnlyDictionary<string, object?>? Details);

/// <summary>The licence status; everyone signed in sees the state and its issues, the rest needs <c>config.licence</c>.</summary>
public sealed record LicenceStatusDto(LicenceState State, IReadOnlyList<LicenceIssueDto> Issues, DateTimeOffset EvaluatedAt,
    LicenceSummary? Licence, Usage? Usage, UsageQuotas? Quotas,
    IReadOnlyList<string>? LicensedFeatures, IReadOnlyDictionary<string, string>? NodeNames, IReadOnlyList<WeakNodeDto>? WeakNodes,
    CheckInDto? CheckIn, DateOnly? ReleasedOn);

/// <summary>The check-in of an online-validated licence; none for another licence.</summary>
/// <param name="PortalMissing">Whether no portal is configured on this node: it cannot check in.</param>
/// <param name="LastSuccessAt">The last one that succeeded.</param>
/// <param name="Failure">Why the last one failed.</param>
public sealed record CheckInDto(bool PortalMissing, DateTimeOffset? LastSuccessAt, CheckInFailure? Failure);

/// <summary>An imported licence.</summary>
/// <param name="LicenceId">The licence.</param>
/// <param name="Version">Its version.</param>
/// <param name="ClockReset">Whether the time of the licence was put right.</param>
/// <param name="PortalMissing">Whether it has to check in with the portal and none is configured on this node.</param>
public sealed record ImportedLicenceDto(string LicenceId, int Version, bool ClockReset, bool PortalMissing);

/// <summary>What publishing a draft would do to the device units.</summary>
public sealed record UnitsForecastDto(decimal Current, decimal Added, decimal Projected, decimal? Limit);

/// <summary>The hashed footprint of this node, why a part is absent, and how many components match each licensed node.</summary>
public sealed record NodeFootprintDto(IReadOnlyDictionary<string, string?> Components, IReadOnlyList<NodeFootprintMatch> Matches,
    IReadOnlyDictionary<string, PartAbsence> Absent);

/// <summary>One accepted licence.</summary>
public sealed record AcceptedLicenceDto(Guid Id, string LicenceId, int Version, DateTimeOffset ImportedAt, Guid? ImportedBy, bool Current);

/// <summary>A warning or a test on its way to one person or endpoint.</summary>
/// <param name="Status">Where it is.</param>
/// <param name="At">Since when.</param>
/// <param name="NextAttemptAt">When it is tried next, while it waits.</param>
/// <param name="Error">Why it waits or failed: a code, or the words of the mail server.</param>
public sealed record WarningStateDto(WarningStatus Status, DateTimeOffset At, DateTimeOffset? NextAttemptAt, string? Error);

/// <summary>How one person is reached over one channel.</summary>
/// <param name="Channel">The channel.</param>
/// <param name="Problem"><c>noChannel</c>, <c>noAddress</c>, <c>notVerified</c>, or none.</param>
/// <param name="Warning">The last warning.</param>
/// <param name="Test">The last test.</param>
public sealed record WarningReachDto(WarningChannelKind Channel, string? Problem, WarningStateDto? Warning, WarningStateDto? Test);

/// <summary>A person who is warned, or a webhook endpoint (then there is no recipient).</summary>
/// <param name="Recipient">The user or contact; a group when nobody is in it.</param>
/// <param name="Name">The name; empty when it is not known.</param>
/// <param name="Problem"><c>unknown</c>, <c>disabled</c>, <c>empty</c>, or none.</param>
/// <param name="Channels">The channels.</param>
public sealed record WarnedDto(WarningRecipient? Recipient, string Name, string? Problem, IReadOnlyList<WarningReachDto> Channels);

/// <summary>The warnings to chosen people: the settings, the channels that can send, and everybody who is warned.</summary>
/// <param name="Settings">The settings.</param>
/// <param name="Names">The names of the chosen recipients, in their order; empty when not known.</param>
/// <param name="Channels">The channels that can send.</param>
/// <param name="People">Everybody who is warned: groups are opened.</param>
public sealed record LicenceWarningsDto(LicenceWarningSettings Settings, IReadOnlyList<string> Names, IReadOnlyList<WarningChannel> Channels, IReadOnlyList<WarnedDto> People);

/// <summary>The REST endpoints of licensing (spec LIC §11).</summary>
public static class LicensingEndpoints
{
    private const string Permission = "config.licence";

    // The file, escaped inside a JSON body.
    private const long MaxImportBytes = 1024 * 1024;

    private const long MaxRequestBytes = 16 * 1024;

    /// <summary>Maps <c>/api/v1/licensing</c>.</summary>
    /// <param name="endpoints">The route builder.</param>
    /// <returns><paramref name="endpoints"/>.</returns>
    public static IEndpointRouteBuilder MapLicensingEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var group = endpoints.MapGroup("/api/v1/licensing").WithTags("Licensing");

        group.MapGet("status", StatusAsync).RequireAuthentication().WithName("Licensing_Status")
            .WithSummary("Licence state; details with config.licence").Produces<LicenceStatusDto>();

        group.MapGet("footprints", ([FromServices] IFootprintCollector collector, [FromServices] ILicenceGate gate) =>
            HttpResults.From(collector.Collect(), reading => ApiResults.Ok(new NodeFootprintDto(
                reading.Footprint.Components.ToDictionary(c => c.Key.ToString().ToLowerInvariant(), c => (string?)c.Value), gate.Status.Licence?.NodeMatches ?? [],
                reading.Absent.ToDictionary(a => a.Key.WireName(), a => a.Value)))))
            .RequirePermission(Permission).ConfigurationEndpoint().WithName("Licensing_Footprints").Produces<NodeFootprintDto>();

        group.MapGet("licences", async (HttpContext http, [FromServices] IDbContextFactory<LicensingDbContext> factory) =>
        {
            await using var db = await factory.CreateDbContextAsync(http.RequestAborted).ConfigureAwait(false);
            var rows = await db.Licences.Select(l => new AcceptedLicenceDto(l.Id, l.LicenceId, l.Version, l.ImportedAt, l.ImportedBy, l.Current))
                .ToListAsync(http.RequestAborted).ConfigureAwait(false);
            return ApiResults.Items(rows.OrderByDescending(l => l.ImportedAt));
        }).RequirePermission(Permission).ConfigurationEndpoint().Produces<ItemsDto<AcceptedLicenceDto>>().WithName("Licensing_Licences").WithSummary("Licence history");

        group.MapPost("licence", async (ImportLicenceBody body, HttpContext http, [FromServices] LicenceImporter importer,
            [FromServices] ILicenceStepUp stepUp, [FromServices] PortalClient portal) =>
        {
            var user = http.CurrentUser();
            if (string.IsNullOrWhiteSpace(body.Licence))
            {
                return HttpResults.Problem(Error.Create(ErrorKind.Validation, LicensingErrors.InvalidSignature, ("reason", "empty")));
            }

            // After the form, so that a mistake there does not cost the proof.
            var proof = stepUp.Consume(body.StepUpToken, user.SessionId);
            if (!proof.IsSuccess)
            {
                return HttpResults.Problem(proof.Error);
            }

            var result = await importer.ImportAsync(body.Licence, user.UserId, http.RequestAborted).ConfigureAwait(false);
            return HttpResults.From(result, imported => ApiResults.Ok(new ImportedLicenceDto(imported.LicenceId, imported.Version, imported.ClockReset,
                imported.Online && !portal.Configured)));
        }).RequirePermission(Permission).ConfigurationEndpoint().WithMetadata(new RequestSizeLimitAttribute(MaxImportBytes))
            .Produces<ImportedLicenceDto>().WithName("Licensing_Import").WithSummary("Import a licence (step-up)");

        group.MapPost("requests", async (LicenceRequestBody body, HttpContext http, [FromServices] LicenceRequests requests,
            [FromServices] SystemInfo info, [FromServices] IClusterMembership? cluster = null) =>
        {
            var form = new RequestForm(body.Kind, body.ActivationCode, body.Message, body.Country);
            var result = await requests.PrepareAsync(form, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false);
            return HttpResults.From(result, prepared => ApiResults.Ok(Dto(prepared, info, cluster)));
        }).RequirePermission(Permission).ConfigurationEndpoint().WithMetadata(new RequestSizeLimitAttribute(MaxRequestBytes))
            .WithName("Licensing_PrepareRequest").WithSummary("Prepare a licence request; nothing is sent").Produces<LicenceRequestDto>();

        group.MapGet("requests", async (HttpContext http, [FromServices] LicenceRequests requests,
                [FromServices] OnlineRequests online, [FromServices] ChipKeys chip) =>
            {
                var read = chip.Last ?? await chip.ReadAsync(http.RequestAborted).ConfigureAwait(false);
                var list = await requests.ListAsync(http.RequestAborted).ConfigureAwait(false);
                return ApiResults.Ok(new LicenceRequestListDto(
                    [.. list.Select(r => new LicenceRequestSummaryDto(r.Id, r.Kind, r.Status, r.CreatedAt, r.CreatedBy, r.Message))], online.Available, read.State));
            })
            .RequirePermission(Permission).ConfigurationEndpoint().WithName("Licensing_Requests").WithSummary("Licence request history")
            .Produces<LicenceRequestListDto>();

        group.MapGet("requests/{id:guid}", async (Guid id, HttpContext http, [FromServices] LicenceRequests requests,
                [FromServices] SystemInfo info, [FromServices] IClusterMembership? cluster = null) =>
                HttpResults.From(await requests.GetAsync(id, http.RequestAborted).ConfigureAwait(false), r => ApiResults.Ok(Dto(r, info, cluster))))
            .RequirePermission(Permission).ConfigurationEndpoint().WithName("Licensing_Request").Produces<LicenceRequestDto>();

        group.MapPost("requests/{id:guid}/file", async (Guid id, HttpContext http, [FromServices] LicenceRequests requests) =>
        {
            var result = await requests.SaveFileAsync(id, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false);
            return HttpResults.From(result, file => Results.File(Encoding.UTF8.GetBytes(file), "application/json", $"watchpoint-{id:N}.wprq"));
        }).RequirePermission(Permission).ConfigurationEndpoint().WithName("Licensing_RequestFile")
            .WithSummary("The signed request file, to upload at the portal");

        group.MapPost("requests/{id:guid}/submit", async Task<IResult> (Guid id, SubmitRequestBody body, HttpContext http, [FromServices] OnlineRequests online,
            [FromServices] ILicenceStepUp stepUp) =>
        {
            var user = http.CurrentUser();
            if (!online.Available)
            {
                return HttpResults.Problem(Error.Create(ErrorKind.Unprocessable, LicensingErrors.PortalNotConfigured));
            }

            var proof = stepUp.Consume(body.StepUpToken, user.SessionId);
            if (!proof.IsSuccess)
            {
                return HttpResults.Problem(proof.Error);
            }

            var sent = await online.SubmitAsync(id, body.Sha256, user.UserId, http.RequestAborted).ConfigureAwait(false);
            return sent.IsSuccess ? Results.NoContent() : HttpResults.Problem(sent.Error);
        }).RequirePermission(Permission).ConfigurationEndpoint().WithMetadata(new RequestSizeLimitAttribute(MaxRequestBytes))
            .Produces(StatusCodes.Status204NoContent).WithName("Licensing_SubmitRequest").WithSummary("Send a previewed request to the portal (step-up)");

        group.MapPost("requests/{id:guid}/close", async Task<IResult> (Guid id, HttpContext http, [FromServices] OnlineRequests online) =>
        {
            var closed = await online.StopWaitingAsync(id, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false);
            return closed.IsSuccess ? Results.NoContent() : HttpResults.Problem(closed.Error);
        }).RequirePermission(Permission).ConfigurationEndpoint().Produces(StatusCodes.Status204NoContent).WithName("Licensing_CloseRequest")
            .WithSummary("Stop waiting for the portal's answer");

        group.MapGet("warnings", async (HttpContext http, [FromServices] LicenceWarnings warnings) => await WarningsAsync(http, warnings).ConfigureAwait(false))
            .RequirePermission(Permission).ConfigurationEndpoint().WithName("Licensing_Warnings")
            .WithSummary("Who is warned about the licence, and what became of it").Produces<LicenceWarningsDto>();

        group.MapPut("warnings", async (LicenceWarningSettings body, HttpContext http, [FromServices] WarningSettingsStore store, [FromServices] LicenceWarnings warnings) =>
        {
            var saved = await store.SaveAsync(body, http.ExpectedVersion(), http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false);
            return saved.IsSuccess ? await WarningsAsync(http, warnings).ConfigureAwait(false) : HttpResults.Problem(saved.Error);
        }).RequirePermission(Permission).ConfigurationEndpoint().Versioned().WithMetadata(new RequestSizeLimitAttribute(MaxRequestBytes))
            .WithName("Licensing_SaveWarnings").WithSummary("Change who is warned about the licence").Produces<LicenceWarningsDto>();

        group.MapPost("warnings/test", async Task<IResult> (HttpContext http, [FromServices] LicenceWarnings warnings) =>
        {
            var sent = await warnings.TestAsync(http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false);
            return sent.IsSuccess ? Results.NoContent() : HttpResults.Problem(sent.Error);
        }).RequirePermission(Permission).ConfigurationEndpoint().Produces(StatusCodes.Status204NoContent).WithName("Licensing_TestWarnings")
            .WithSummary("Send a test to everybody who is warned, once a minute at most");

        // Optional to the binder, so that who may not call it is told that, and not that the draft is missing.
        group.MapGet("forecast", async Task<IResult> (Guid? draft, HttpContext http, [FromServices] IDraftService drafts,
            [FromServices] DraftForecast forecast) =>
        {
            // Its makers only, who see the whole draft: a part of it would give a number too low. Only the number leaves.
            var read = await drafts.GetAsync(DraftId.From(draft ?? Guid.Empty), http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false);
            if (!read.TryGetValue(out var own, out var error))
            {
                return HttpResults.Problem(error);
            }

            var units = await forecast.ComputeAsync(own.Entries, http.RequestAborted).ConfigureAwait(false);
            return ApiResults.Ok(new UnitsForecastDto(units.Current, units.Added, units.Projected, units.Limit));
        }).RequirePermission(Permission).ConfigurationEndpoint().WithName("Licensing_Forecast")
            .WithSummary("Device units after publishing a draft").Produces<UnitsForecastDto>();

        return endpoints;
    }

    private static async Task<IResult> WarningsAsync(HttpContext http, LicenceWarnings warnings)
    {
        static WarningStateDto? State(WarningOutcome? outcome) => outcome is null ? null : new WarningStateDto(outcome.Status, outcome.At, outcome.NextAttemptAt, outcome.Error);
        static IReadOnlyList<WarningReachDto> Channels(IEnumerable<WarningView> views) =>
            [.. views.Select(v => new WarningReachDto(v.Target.Channel, v.Target.Problem, State(v.Warning), State(v.Test)))];
        var (settings, channels, names, people, views) = await warnings.ViewAsync(http.RequestAborted).ConfigureAwait(false);
        var byPerson = views.Where(v => v.Target.Person is not null).ToLookup(v => v.Target.Person!.Recipient);
        return HttpResults.Versioned(new LicenceWarningsDto(settings.Settings, names, channels,
        [
            .. people.Select(p => new WarnedDto(p.Recipient, p.Name, p.Problem, Channels(byPerson[p.Recipient]))),
            .. views.Where(v => v.Target.Webhook is not null).Select(v => new WarnedDto(null, v.Target.Webhook!, null, Channels([v]))),
        ]), settings.Version);
    }

    private static LicenceRequestDto Dto(PreparedRequest r, SystemInfo info, IClusterMembership? cluster) =>
        new(r.Id, r.Kind, r.Document, r.Sha256, r.Status, r.CreatedAt, Weak(r.WeakNodes, NodeNames(info, cluster)));

    private static IReadOnlyList<WeakNodeDto> Weak(IReadOnlyList<WeakNode> nodes, Dictionary<string, string> names) =>
        [.. nodes.Select(n => new WeakNodeDto(n.NodeId, names.GetValueOrDefault(n.NodeId, n.NodeId), n.Missing))];

    // What the licence calls a node by its id, people call by its name.
    private static Dictionary<string, string> NodeNames(SystemInfo info, IClusterMembership? cluster)
    {
        var names = (cluster?.Members ?? []).ToDictionary(m => m.Id.ToString(), m => m.Name, StringComparer.Ordinal);
        names[info.NodeId.ToString("D")] = info.NodeName;
        return names;
    }

    private static async Task<IReadOnlyList<WeakNodeDto>?> WeakAsync(NodeFootprints footprints, Dictionary<string, string> names, CancellationToken ct)
    {
        try
        {
            return Weak(WeakNode.Among((await footprints.ReadAsync(names.Keys, ct).ConfigureAwait(false)).Values), names);
        }
#pragma warning disable CA1031 // The state of the licence is told without the database too.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    private static async Task<CheckInDto?> CheckInAsync(IDbContextFactory<LicensingDbContext> factory, PortalClient portal, string licence, CancellationToken ct)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var row = await db.CheckIns.FirstOrDefaultAsync(c => c.LicenceId == licence, ct).ConfigureAwait(false);
            return new CheckInDto(!portal.Configured, row?.LastSuccessAt, row?.Failure);
        }
#pragma warning disable CA1031 // The state of the licence is told without the database too.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    private static async Task<IResult> StatusAsync(HttpContext http, [FromServices] ILicenceGate gate, [FromServices] LicenceValidator validator,
        [FromServices] NodeFootprints footprints, [FromServices] SystemInfo info, [FromServices] IDbContextFactory<LicensingDbContext> factory,
        [FromServices] PortalClient portal, [FromServices] IReleaseDateProvider released, [FromServices] IClusterMembership? cluster = null)
    {
        // What the licence says about the site is configuration: only its desktop client gets it.
        var user = http.CurrentUser();
        var manages = await user.HasPermissionAsync(PermissionCode.FromTrusted(Permission), http.RequestAborted).ConfigureAwait(false);
        var details = user.ClientKind == ClientKind.Desktop && manages;
        var status = gate.Status;

        // An end that is more than a week away is told to who manages the licence only.
        var all = manages || status.EndIsForEverybody;
        var names = details ? NodeNames(info, cluster) : null;

        // A licence that checks in online goes by the installation: it has no nodes to hold the parts against.
        var weak = names is null || status.Licence is { NodeMatches.Count: 0 } ? null : await WeakAsync(footprints, names, http.RequestAborted).ConfigureAwait(false);
        return ApiResults.Ok(new LicenceStatusDto(
            status.State,
            [.. status.Issues.Where(i => all || i.Kind != LicenceIssueKind.TermEnding).Select(i => new LicenceIssueDto(i.Kind, i.Since, i.Ended && i.GraceUntil > status.EvaluatedAt ? status.EvaluatedAt : i.GraceUntil, details ? i.Details : null))],
            status.EvaluatedAt,
            details ? status.Licence : null,
            details ? status.Usage : null,
            details ? validator.CachedQuotas : null,
            details ? [.. validator.CachedFeatures.Order(StringComparer.Ordinal)] : null,
            names,
            weak,
            details && status.Licence is { Online: true } online ? await CheckInAsync(factory, portal, online.LicenceId, http.RequestAborted).ConfigureAwait(false) : null,
            details ? released.GetReleaseDate() : null));
    }
}
