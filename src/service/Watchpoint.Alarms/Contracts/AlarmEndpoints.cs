using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Alarms.Live;
using Watchpoint.Api.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Alarms.Contracts;

/// <summary>Permission codes of the alarms endpoints (spec ALM §8).</summary>
public static class AlarmPermissions
{
    /// <summary>See active alarms.</summary>
    public const string View = "alarms.view";

    /// <summary>Acknowledge alarms and answer the steps of their procedure.</summary>
    public const string Acknowledge = "alarms.acknowledge";

    /// <summary>Comment on alarms.</summary>
    public const string Comment = "alarms.comment";

    /// <summary>Transfer alarms, and take them.</summary>
    public const string Transfer = "alarms.transfer";

    /// <summary>Shelve alarms, for as long as the grant allows, and end the shelving.</summary>
    public const string Shelve = "alarms.shelve";

    /// <summary>Close alarms.</summary>
    public const string Close = "alarms.close";

    /// <summary>Close alarms without the report their rule asks for.</summary>
    public const string CloseWithoutReport = "alarms.closeWithoutReport";

    /// <summary>Switch the sound of the alarms off for a while.</summary>
    public const string Mute = "alarms.mute";

    /// <summary>Let a script raise alarms (spec SCR §7).</summary>
    public const string RaiseByScript = "alarms.raise.script";

    /// <summary>See rules.</summary>
    public const string ConfigView = "config.alarms.view";

    /// <summary>Change rules and settings.</summary>
    public const string ConfigEdit = "config.alarms.edit";
}

/// <summary>The HTTP endpoints of the alarms (spec ALM §8).</summary>
public static class AlarmEndpoints
{
    /// <summary>
    /// Why somebody may not save a rule for the automations it starts; one that does not compile is refused for that. A proof cannot be given here: such a rule is
    /// published from a draft, as after every quick edit (spec CFG §7.1).
    /// </summary>
    private static Error? Refusal(AlarmRuleService rules, AlarmRule rule, HttpContext http)
    {
        if (!rules.Validate(rule).Valid)
        {
            return null;
        }

        var (problems, needsProof) = http.RequestServices.GetRequiredService<Internal.Actions.RuleAutomations>().Check(rule, http.CurrentUser().UserId);
        return problems.Count > 0 ? CommonErrors.ValidationFailed(problems) : needsProof ? Identity.Contracts.IdentityErrors.StepUpRequired() : null;
    }

    private static Error? Refusal(Procedure procedure, HttpContext http) =>
        http.RequestServices.GetRequiredService<Internal.Actions.RuleAutomations>().Check(procedure) is { Count: > 0 } problems ? CommonErrors.ValidationFailed(problems) : null;

    /// <summary>The longest time the sound can be off: 1 h.</summary>
    private const int MaxMuteSeconds = 3_600;

    /// <summary>Maps the endpoints.</summary>
    /// <param name="endpoints">The route builder.</param>
    /// <returns>The same builder.</returns>
    public static IEndpointRouteBuilder MapAlarmEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var g = endpoints.MapGroup("/api/v1/alarms").WithTags("Alarms");
        g.MapGet("/", ListAsync).RequirePermission(AlarmPermissions.View).OperationRead().Produces<IReadOnlyList<AlarmDto>>().WithName("Alarms_List").WithSummary("Active alarms");
        g.MapGet("/counters", CountersAsync).RequirePermission(AlarmPermissions.View).OperationRead().Produces<AlarmCounters>().WithName("Alarms_Counters").WithSummary("Counters of active alarms");
        g.MapGet("/{id:guid}", GetAsync).RequirePermission(AlarmPermissions.View).OperationRead().Produces<DetailDto>().WithName("Alarms_Get").WithSummary("An alarm with its timeline");
        g.MapPost("/acknowledge", AcknowledgeManyAsync).RequirePermission(AlarmPermissions.Acknowledge).Repeatable().Produces<AcknowledgedDto>().WithName("Alarms_AcknowledgeMany").WithSummary("Acknowledge several alarms");
        g.MapPost("/{id:guid}/acknowledge", (Guid id, HttpContext h, [FromServices] IAlarmService s) => Run(h, s, id, (a, ct) => s.AcknowledgeAsync(AlarmId.From(id), a, ct)))
            .RequirePermission(AlarmPermissions.Acknowledge).Repeatable().Produces(StatusCodes.Status204NoContent).WithName("Alarms_Acknowledge").WithSummary("Acknowledge an alarm");
        g.MapPost("/{id:guid}/comment", (Guid id, CommentBody? b, HttpContext h, [FromServices] IAlarmService s) =>
            Run(h, s, id, (a, ct) => s.CommentAsync(AlarmId.From(id), a, b?.Text ?? string.Empty, b?.Attachments?.Select(FileId.From).ToList(), ct)))
            .RequirePermission(AlarmPermissions.Comment).Repeatable().Produces(StatusCodes.Status204NoContent).WithName("Alarms_Comment").WithSummary("Comment on an alarm");
        g.MapPost("/{id:guid}/transfer", (Guid id, TransferBody? b, HttpContext h, [FromServices] IAlarmService s) =>
            Run(h, s, id, (a, ct) => s.TransferAsync(AlarmId.From(id), a, new AlarmOwner(b?.User is { } u ? UserId.From(u) : null, b?.Group is { } gr ? UserGroupId.From(gr) : null), b?.Message, ct)))
            .RequirePermission(AlarmPermissions.Transfer).Repeatable().Produces(StatusCodes.Status204NoContent).WithName("Alarms_Transfer").WithSummary("Transfer an alarm to a user or group");
        g.MapPost("/{id:guid}/take", (Guid id, HttpContext h, [FromServices] IAlarmService s) => Run(h, s, id, (a, ct) => s.TakeOwnershipAsync(AlarmId.From(id), a, ct)))
            .RequirePermission(AlarmPermissions.Transfer).Repeatable().Produces(StatusCodes.Status204NoContent).WithName("Alarms_Take").WithSummary("Take ownership of an alarm");
        g.MapPost("/{id:guid}/shelve", (Guid id, ShelveBody? b, HttpContext h, [FromServices] IAlarmService s) =>
            Run(h, s, id, (a, ct) => s.ShelveAsync(AlarmId.From(id), a, TimeSpan.FromSeconds(b?.DurationSeconds ?? 0), b?.Reason ?? string.Empty, ct)))
            .RequirePermission(AlarmPermissions.Shelve).Repeatable().Produces(StatusCodes.Status204NoContent).WithName("Alarms_Shelve").WithSummary("Shelve an alarm");
        g.MapPost("/{id:guid}/unshelve", (Guid id, HttpContext h, [FromServices] IAlarmService s) => Run(h, s, id, (a, ct) => s.UnshelveAsync(AlarmId.From(id), a, ct)))
            .RequirePermission(AlarmPermissions.Shelve).Repeatable().Produces(StatusCodes.Status204NoContent).WithName("Alarms_Unshelve").WithSummary("End the shelving of an alarm");
        g.MapPost("/{id:guid}/close", (Guid id, CloseBody? b, HttpContext h, [FromServices] IAlarmService s) => Run(h, s, id, (a, ct) => s.CloseAsync(AlarmId.From(id), a, b?.Report, ct)))
            .RequirePermission(AlarmPermissions.Close).Repeatable().Produces(StatusCodes.Status204NoContent).WithName("Alarms_Close").WithSummary("Close an alarm");
        g.MapPost("/{id:guid}/procedure/{stepId}", (Guid id, string stepId, AnswerBody? b, HttpContext h, [FromServices] IAlarmService s) =>
            Run(h, s, id, (a, ct) => s.AnswerProcedureStepAsync(AlarmId.From(id), a, stepId, new ProcedureAnswer(b?.Value ?? string.Empty, b?.FalseAlarm ?? false), ct)))
            .RequirePermission(AlarmPermissions.Acknowledge).Repeatable().Produces(StatusCodes.Status204NoContent).WithName("Alarms_AnswerStep").WithSummary("Answer a procedure step");
        g.MapPost("/sound/mute", MuteSound).RequirePermission(AlarmPermissions.Mute).Repeatable().Produces(StatusCodes.Status204NoContent)
            .WithName("Alarms_MuteSound").WithSummary("Record that the sound of the alarms was switched off for a while");
        AlarmHistoryEndpoints.Map(endpoints);

        var rules = endpoints.MapGroup("/api/v1/alarm-rules").WithTags("Alarm rules");
        rules.MapGet("/", (AlarmRuleService s) => Results.Json(s.List(), ApiJson.Options)).RequirePermission(AlarmPermissions.ConfigView).Produces<IReadOnlyList<AlarmRule>>().WithName("AlarmRules_List").WithSummary("List rules");
        rules.MapGet("/problems", (AlarmRuleService s) => Results.Json(s.Faults(), ApiJson.Options)).RequirePermission(AlarmPermissions.ConfigView).Produces<IReadOnlyList<AlarmRuleFault>>().WithName("AlarmRules_Problems").WithSummary("Stored rules with a problem");
        rules.MapGet("/{id:guid}", (Guid id, AlarmRuleService s) => HttpResults.From(s.Get(AlarmRuleId.From(id)), r => HttpResults.Versioned(r, r.Version)))
            .RequirePermission(AlarmPermissions.ConfigView).Produces<AlarmRule>().WithName("AlarmRules_Get").WithSummary("One rule");
        rules.MapPost("/", async (AlarmRule? body, AlarmRuleService s, HttpContext h) =>
            body is null ? HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/")]))
                : Refusal(s, body with { Id = default }, h) is { } refused ? HttpResults.Problem(refused)
                : HttpResults.From(await s.SaveAsync(body, create: true, h.RequestAborted).ConfigureAwait(false), r => HttpResults.CreatedVersioned("/api/v1/alarm-rules/" + r.Id.Value, r, r.Version)))
            .RequirePermission(AlarmPermissions.ConfigEdit).ConfigurationEndpoint().Produces<AlarmRule>(StatusCodes.Status201Created).WithName("AlarmRules_Create").WithSummary("Create a rule");
        rules.MapPatch("/{id:guid}", async (Guid id, AlarmRule? body, AlarmRuleService s, HttpContext h) =>
        {
            if (body is null)
            {
                return HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/")]));
            }

            var rule = body with { Id = AlarmRuleId.From(id) };
            if (Refusal(s, rule, h) is { } refused)
            {
                return HttpResults.Problem(refused);
            }

            return HttpResults.From(await s.SaveAsync(rule, create: false, h.ExpectedVersion(), h.RequestAborted).ConfigureAwait(false), r => HttpResults.Versioned(r, r.Version));
        }).RequirePermission(AlarmPermissions.ConfigEdit).ConfigurationEndpoint().Produces<AlarmRule>().WithName("AlarmRules_Replace").WithSummary("Replace a rule (the whole document)");
        rules.MapDelete("/{id:guid}", async (Guid id, AlarmRuleService s, HttpContext h) =>
            HttpResults.From(await s.DeleteAsync(AlarmRuleId.From(id), h.RequestAborted).ConfigureAwait(false), () => Results.NoContent()))
            .RequirePermission(AlarmPermissions.ConfigEdit).ConfigurationEndpoint().Produces(StatusCodes.Status204NoContent).WithName("AlarmRules_Delete").WithSummary("Delete a rule");
        rules.MapPost("/validate", (AlarmRule? body, AlarmRuleService s) =>
            body is null ? HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/")])) : Results.Json(s.Validate(body), ApiJson.Options))
            .RequirePermission(AlarmPermissions.ConfigEdit).ConfigurationEndpoint().Produces<AlarmRuleValidation>().WithName("AlarmRules_Validate").WithSummary("Compile a rule without saving it");
        rules.MapPost("/scope-preview", (RuleScope? body, RuleTools t) =>
            body is null ? HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/")])) : Results.Json(t.Preview(body), ApiJson.Options))
            .RequirePermission(AlarmPermissions.ConfigView).ConfigurationEndpoint().Produces<ScopePreview>().WithName("AlarmRules_ScopePreview").WithSummary("Count the devices a scope matches, with the first 50 by name");
        rules.MapPost("/test-condition", async (TestConditionBody? body, RuleTools t, HttpContext h) =>
            body is not { Expression: { } expression, DeviceId: { } device }
                ? HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.RequiredAt(body?.Expression is null ? "/expression" : "/deviceId")]))
                : HttpResults.From(t.Test(expression, DeviceId.From(device), await h.CurrentUser().GetVisibleScopeAsync(PermissionCode.FromTrusted(RegistryEndpoints.ViewPermission), h.RequestAborted).ConfigureAwait(false),
                    await h.CurrentUser().GetVisibleScopeAsync(PermissionCode.FromTrusted(PersonalData.Permission), h.RequestAborted).ConfigureAwait(false)), r => Results.Json(r, ApiJson.Options)))
            .RequirePermission(AlarmPermissions.ConfigEdit).ConfigurationEndpoint().Produces<ConditionTest>().WithName("AlarmRules_TestCondition").WithSummary("Evaluate an expression with the current values of a device");

        var overrides = endpoints.MapGroup("/api/v1/alarm-rule-overrides").WithTags("Alarm rules");
        overrides.MapGet("/", (AlarmRuleService s) => Results.Json(s.Overrides(), ApiJson.Options)).RequirePermission(AlarmPermissions.ConfigView).Produces<IReadOnlyList<RuleOverride>>().WithName("AlarmOverrides_List").WithSummary("List overrides");
        overrides.MapPost("/", async (RuleOverride? body, AlarmRuleService s, HttpContext h) =>
            body is null ? HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/")]))
                : HttpResults.From(await s.SaveOverrideAsync(body, create: true, h.RequestAborted).ConfigureAwait(false), o => Results.Json(o, ApiJson.Options, statusCode: StatusCodes.Status201Created)))
            .RequirePermission(AlarmPermissions.ConfigEdit).ConfigurationEndpoint().Produces<RuleOverride>(StatusCodes.Status201Created).WithName("AlarmOverrides_Create").WithSummary("Create an override");
        overrides.MapPatch("/{id:guid}", async (Guid id, RuleOverride? body, AlarmRuleService s, HttpContext h) =>
            body is null ? HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/")]))
                : HttpResults.From(await s.SaveOverrideAsync(body with { Id = id }, create: false, h.RequestAborted).ConfigureAwait(false), o => Results.Json(o, ApiJson.Options)))
            .RequirePermission(AlarmPermissions.ConfigEdit).ConfigurationEndpoint().Produces<RuleOverride>().WithName("AlarmOverrides_Replace").WithSummary("Replace an override");
        overrides.MapDelete("/{id:guid}", async (Guid id, AlarmRuleService s, HttpContext h) =>
            HttpResults.From(await s.DeleteOverrideAsync(id, h.RequestAborted).ConfigureAwait(false), () => Results.NoContent()))
            .RequirePermission(AlarmPermissions.ConfigEdit).ConfigurationEndpoint().Produces(StatusCodes.Status204NoContent).WithName("AlarmOverrides_Delete").WithSummary("Delete an override");

        var procedures = endpoints.MapGroup("/api/v1/procedures").WithTags("Alarm rules");
        procedures.MapGet("/", (Internal.Procedures.ProcedureService s) => Results.Json(s.List(), ApiJson.Options))
            .RequirePermission(AlarmPermissions.ConfigView).Produces<IReadOnlyList<Procedure>>().WithName("Procedures_List").WithSummary("List procedures (current versions)");
        procedures.MapGet("/{id:guid}", (Guid id, Internal.Procedures.ProcedureService s) => HttpResults.From(s.Get(ProcedureId.From(id)), p => HttpResults.Versioned(p, p.Version)))
            .RequirePermission(AlarmPermissions.ConfigView).Produces<Procedure>().WithName("Procedures_Get").WithSummary("One procedure");
        procedures.MapPost("/", async (Procedure? body, Internal.Procedures.ProcedureService s, HttpContext h) =>
            body is null ? HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/")]))
                : Refusal(body, h) is { } refused ? HttpResults.Problem(refused)
                : HttpResults.From(await s.SaveAsync(body, create: true, h.RequestAborted).ConfigureAwait(false), p => HttpResults.CreatedVersioned("/api/v1/procedures/" + p.Id.Value, p, p.Version)))
            .RequirePermission(AlarmPermissions.ConfigEdit).ConfigurationEndpoint().Produces<Procedure>(StatusCodes.Status201Created).WithName("Procedures_Create").WithSummary("Create a procedure");
        procedures.MapPatch("/{id:guid}", async (Guid id, Procedure? body, Internal.Procedures.ProcedureService s, HttpContext h) =>
        {
            if (body is null)
            {
                return HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/")]));
            }

            if (Refusal(body, h) is { } refused)
            {
                return HttpResults.Problem(refused);
            }

            return HttpResults.From(await s.SaveAsync(body with { Id = ProcedureId.From(id) }, create: false, h.ExpectedVersion(), h.RequestAborted).ConfigureAwait(false), p => HttpResults.Versioned(p, p.Version));
        }).RequirePermission(AlarmPermissions.ConfigEdit).ConfigurationEndpoint().Produces<Procedure>().WithName("Procedures_Replace").WithSummary("Replace a procedure (a new version)");
        procedures.MapDelete("/{id:guid}", async (Guid id, Internal.Procedures.ProcedureService s, AlarmRuleService rules, HttpContext h) =>
            HttpResults.From(await s.DeleteAsync(ProcedureId.From(id), rules.UsingProcedure, h.RequestAborted).ConfigureAwait(false), () => Results.NoContent()))
            .RequirePermission(AlarmPermissions.ConfigEdit).ConfigurationEndpoint().Produces(StatusCodes.Status204NoContent).WithName("Procedures_Delete").WithSummary("Delete a procedure no rule uses");

        endpoints.MapGet("/api/v1/alarm-rule-templates", async (IEnumerable<IAlarmRuleTemplateSource> sources, AlarmRuleService s, TemplateStates states, HttpContext h) =>
                Results.Json(Templates(sources, s, await states.GetAsync(h.RequestAborted).ConfigureAwait(false)), ApiJson.Options))
            .RequirePermission(AlarmPermissions.ConfigView).WithTags("Alarm rules").Produces<IReadOnlyList<AlarmTemplateDto>>().WithName("AlarmTemplates_List").WithSummary("Rule templates with their installed, dismissed and changed-since-installation flags");

        var settings = endpoints.MapGroup("/api/v1/alarm-settings").WithTags("Alarm rules");
        settings.MapGet("/", (PriorityBands bands) => HttpResults.Versioned(new SettingsDto([.. bands.Bands]), bands.Version))
            .RequirePermission(AlarmPermissions.ConfigEdit).Produces<SettingsDto>().WithName("AlarmSettings_Get").WithSummary("Priority bands");
        settings.MapPut("/", async (SettingsDto? body, AlarmSettings alarms, HttpContext h) =>
            HttpResults.From(await alarms.SaveBandsAsync(body?.Bands, h.ExpectedVersion(), h.RequestAborted).ConfigureAwait(false),
                saved => HttpResults.Versioned(new SettingsDto([.. saved.Bands]), saved.Version)))
            .RequirePermission(AlarmPermissions.ConfigEdit).ConfigurationEndpoint().Versioned().Produces<SettingsDto>().WithName("AlarmSettings_Put").WithSummary("Replace the priority bands");
        return endpoints;
    }

    internal sealed record CommentBody(string? Text, IReadOnlyList<Guid>? Attachments);

    internal sealed record MuteBody(double? DurationSeconds);

    internal sealed record TransferBody(Guid? User, Guid? Group, string? Message);

    internal sealed record ShelveBody(double? DurationSeconds, string? Reason);

    internal sealed record CloseBody(string? Report);

    internal sealed record AnswerBody(string? Value, bool? FalseAlarm);

    internal sealed record AcknowledgeBody(IReadOnlyList<Guid>? Ids);

    internal sealed record TestConditionBody(string? Expression, Guid? DeviceId);

    /// <summary>What became of each alarm of a request for several.</summary>
    internal sealed record AcknowledgedDto(IReadOnlyList<AcknowledgedItemDto> Results);

    internal sealed record AcknowledgedItemDto(Guid Id, bool Ok, RefusedDto? Error);

    internal sealed record RefusedDto(string Code, IReadOnlyDictionary<string, object?> Args);

    internal sealed record SettingsDto(IReadOnlyList<PriorityBand> Bands);

    /// <summary>A template and its state on the site.</summary>
    /// <param name="Key">The template key.</param>
    /// <param name="Template">The template.</param>
    /// <param name="RuleId">The site rule created from it.</param>
    /// <param name="Installed">A site rule exists.</param>
    /// <param name="Changed">The template changed since its site rule was created (the rule is not modified).</param>
    /// <param name="Dismissed">A user deleted the site rule: the template is not installed again.</param>
    internal sealed record AlarmTemplateDto(string Key, AlarmRule Template, Guid? RuleId, bool Installed, bool Changed, bool Dismissed);

    /// <summary>A timeline entry of the history, with the names of the actor and of the session's workstation as they are now, or what the client called
    /// its workstation then, not verified.</summary>
    internal sealed record AlarmTimelineDto(DateTimeOffset Time, Guid RecordId, string Kind, Guid? ActorUser, string? ActorUserName, Guid? ActorSession, short? ClientKind,
        string? ActorWorkstationName, bool ActorWorkstationVerified, JsonElement Body)
    {
        public static AlarmTimelineDto Of(AlarmTimelineEntry e, IUserNames names, IReadOnlyDictionary<Guid, string> workstations) =>
            new(e.Time, e.RecordId, e.Kind, e.ActorUser, names.NameOf(e.ActorUser is { } user ? UserId.From(user) : null), e.ActorSession, e.ClientKind,
                WorkstationOf(e) is { } workstation ? workstations.GetValueOrDefault(workstation) : Text(e, "workstationName"), WorkstationOf(e) is not null, e.Body);

        public static Guid? WorkstationOf(AlarmTimelineEntry e) =>
            Guid.TryParse(Text(e, "workstation"), out var workstation) ? workstation : null;

        private static string? Text(AlarmTimelineEntry e, string name) =>
            e.Body.ValueKind is JsonValueKind.Object && e.Body.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String ? value.GetString() : null;
    }

    internal sealed record DetailDto(AlarmDto Alarm, AlarmRights Rights, IReadOnlyList<AlarmTimelineDto> Timeline, Internal.Procedures.ProcedureDto? Procedure = null,
        IReadOnlyDictionary<string, ProcedureAnswer>? ProcedureAnswers = null);

    private static IReadOnlyList<AlarmTemplateDto> Templates(IEnumerable<IAlarmRuleTemplateSource> sources, AlarmRuleService rules, IReadOnlyDictionary<string, TemplateState> states)
    {
        var installed = rules.List();
        return [.. sources.SelectMany(s => s.Templates).Select(t =>
        {
            var rule = installed.FirstOrDefault(r => r.TemplateKey == t.Key);
            return new AlarmTemplateDto(t.Key, t, rule?.Id.Value, rule is not null, rule is not null && TemplateStates.Changed(states, t),
                states.GetValueOrDefault(t.Key)?.Dismissed == true);
        })];
    }

    private static async Task<IResult> Run(HttpContext http, IAlarmService service, Guid id, Func<AlarmActor, CancellationToken, Task<Result>> action)
    {
        _ = service;
        _ = id;
        var user = http.CurrentUser();
        var actor = Actor(user) with { Request = http.OperationId() };
        return HttpResults.From(await action(actor, http.RequestAborted).ConfigureAwait(false), () => Results.NoContent());
    }

    /// <summary>The screen is silent already: this only tells who did it, for the audit (ALM §7.6).</summary>
    private static IResult MuteSound(MuteBody? body, HttpContext http, [FromServices] Internal.Lifecycle.AlarmAudit audit)
    {
        if (body?.DurationSeconds is not (>= 1 and <= MaxMuteSeconds))
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.OutOfRangeAt("/durationSeconds", 1, MaxMuteSeconds)]));
        }

        audit.Muted(Actor(http.CurrentUser()) with { Request = http.OperationId() }, TimeSpan.FromSeconds(body.DurationSeconds.Value));
        return Results.NoContent();
    }

    private static async Task<IResult> AcknowledgeManyAsync(AcknowledgeBody? body, HttpContext http, [FromServices] IAlarmService service)
    {
        if (body?.Ids is not { } ids)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/ids")]));
        }

        var user = http.CurrentUser();
        var actor = Actor(user) with { Request = http.OperationId() };
        var result = await service.AcknowledgeManyAsync([.. ids.Select(AlarmId.From)], actor, http.RequestAborted).ConfigureAwait(false);
        return HttpResults.From(result, r => Results.Json(
            new AcknowledgedDto([.. r.Items.Select(i => new AcknowledgedItemDto(i.Id.Value, i.Error is null, i.Error is null ? null : new RefusedDto(i.Error.Code.Value, i.Error.Args)))]), ApiJson.Options));
    }

    private static async Task<IResult> ListAsync(HttpContext http, [FromServices] IAlarmQuery query, [FromServices] AlarmsTopic dto)
    {
        var user = http.CurrentUser();
        var filter = Bind(http, user);
        if (!filter.TryGetValue(out var f, out var error))
        {
            return HttpResults.Problem(error);
        }

        var scope = await user.GetVisibleScopeAsync(PermissionCode.FromTrusted(AlarmPermissions.View), http.RequestAborted).ConfigureAwait(false);
        return Results.Json(query.GetActive(f, scope).Select(a => dto.Dto(a, user)).ToList(), ApiJson.Options);
    }

    private static async Task<IResult> CountersAsync(HttpContext http, [FromServices] IAlarmQuery query)
    {
        var user = http.CurrentUser();
        var filter = Bind(http, user);
        if (!filter.TryGetValue(out var f, out var error))
        {
            return HttpResults.Problem(error);
        }

        var scope = await user.GetVisibleScopeAsync(PermissionCode.FromTrusted(AlarmPermissions.View), http.RequestAborted).ConfigureAwait(false);
        return Results.Json(query.GetCounters(f, scope), ApiJson.Options);
    }

    private static async Task<IResult> GetAsync(Guid id, HttpContext http, [FromServices] IAlarmQuery query, [FromServices] AlarmsTopic dto, [FromServices] IHistoryQueries history,
        [FromServices] Internal.Procedures.IProcedureCatalog procedures, [FromServices] Internal.Procedures.IAlarmContactDirectory contacts, [FromServices] AlarmQuery visibility,
        [FromServices] IUserNames names, [FromServices] IWorkstationService workstations, [FromServices] AlarmActionRights rights)
    {
        var user = http.CurrentUser();
        if (!query.Get(AlarmId.From(id)).TryGetValue(out var alarm, out var error))
        {
            return HttpResults.Problem(error);
        }

        var scope = await user.GetVisibleScopeAsync(PermissionCode.FromTrusted(AlarmPermissions.View), http.RequestAborted).ConfigureAwait(false);
        if (!visibility.Matches(alarm, AlarmFilter.All with { ForUser = user.UserId, Workstation = Workstation(user) }, scope))
        {
            return HttpResults.Problem(Error.NotFound(AlarmErrors.NotFound, ("id", id.ToString())));
        }

        var timeline = await history.GetAlarmTimelineAsync(alarm.Id, http.RequestAborted).ConfigureAwait(false);
        var entries = timeline.TryGetValue(out var read, out _) ? read : [];
        var stations = await workstations.NamesAsync([.. entries.Select(AlarmTimelineDto.WorkstationOf).OfType<Guid>().Distinct()], http.RequestAborted).ConfigureAwait(false);
        var procedure = alarm.Procedure is { } pid ? (alarm.ProcedureVersion is { } v ? procedures.Version(pid, v) : null) ?? procedures.Current(pid) : null;
        return Results.Json(
            new DetailDto(dto.Dto(alarm, user), rights.Of(Actor(user), alarm), [.. entries.Select(e => AlarmTimelineDto.Of(e, names, stations))],
                procedure is null ? null : Internal.Procedures.ProcedureDto.For(procedure, alarm, contacts), procedure is null ? null : alarm.ProcedureAnswers),
            ApiJson.Options);
    }

    /// <summary>A signed-in person as the actor of an action.</summary>
    /// <param name="user">The person.</param>
    /// <returns>The actor.</returns>
    internal static AlarmActor Actor(ICurrentUser user) => new(user.UserId, user.SessionId, user.ClientKind, user.WorkstationId, user.WorkstationName);

    /// <summary>The session's workstation, for the audience check (ALM §13).</summary>
    /// <param name="user">The reader.</param>
    /// <returns>The workstation, or <see langword="null"/>.</returns>
    internal static WorkstationId? Workstation(ICurrentUser user) => AlarmActionRights.WorkstationOf(user.WorkstationId);

    internal static Result<AlarmFilter> Bind(HttpContext http, ICurrentUser user)
    {
        var q = http.Request.Query;
        List<FieldError> errors = [];

        int? Int(string name)
        {
            if (!q.TryGetValue(name, out var v))
            {
                return null;
            }

            if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
            {
                return n;
            }

            errors.Add(CommonErrors.InvalidFormatAt("/query/" + name, "integer"));
            return null;
        }

        bool? Flag(string name) => q.TryGetValue(name, out var v) ? string.Equals(v, "true", StringComparison.OrdinalIgnoreCase) : null;

        List<T> Many<T>(string name, Func<string, T?> parse)
            where T : struct
        {
            List<T> list = [];
            foreach (var text in q[name].SelectMany(v => (v ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
            {
                if (parse(text) is { } value)
                {
                    list.Add(value);
                }
                else
                {
                    errors.Add(CommonErrors.InvalidFormatAt("/query/" + name, "value"));
                }
            }

            return list;
        }

        var states = Many("state", t => Enum.TryParse<AlarmState>(t, ignoreCase: true, out var s) && Enum.IsDefined(s) ? s : (AlarmState?)null);
        var locations = Many("location", t => Guid.TryParse(t, out var g) ? LocationId.From(g) : (LocationId?)null);
        var categories = Many("category", t => Enum.TryParse<Category>(t, ignoreCase: true, out var c) && Enum.IsDefined(c) ? c : (Category?)null);
        var rules = Many("rule", t => Guid.TryParse(t, out var g) ? AlarmRuleId.From(g) : (AlarmRuleId?)null);
        var filter = new AlarmFilter(
            Int("minPriority"), Int("maxPriority"), states.Count > 0 ? states : null, locations.Count > 0 ? locations : null, categories.Count > 0 ? categories : null,
            Flag("mine"), Flag("unassigned"), user.UserId, rules.Count > 0 ? rules : null, Workstation(user));
        return errors.Count > 0 ? CommonErrors.ValidationFailed(errors) : filter;
    }
}
