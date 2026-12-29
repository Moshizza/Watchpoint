using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Api.Contracts;
using Watchpoint.Automations.Internal.Compile;
using Watchpoint.Automations.Internal.Configuration;
using Watchpoint.Automations.Internal.Control;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Automations.Internal.History;
using Watchpoint.Automations.Internal.Storage;
using Watchpoint.Automations.Internal.Templates;
using Watchpoint.Automations.Internal.Trial;
using Watchpoint.Automations.Internal.Triggers;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Automations.Contracts;

/// <summary>Permission codes of the automations on the operation side (spec AUT §10); their scope is the place of the automation.</summary>
public static class AutomationPermissions
{
    /// <summary>See automations and their runs.</summary>
    public const string View = "automations.view";

    /// <summary>Start automations by hand.</summary>
    public const string Run = "automations.run";

    /// <summary>End runs.</summary>
    public const string Control = "automations.control";

    /// <summary>Answer the questions of automations.</summary>
    public const string Answer = "automations.answer";

    /// <summary>Show cameras on the screens of others: for the script users of automations.</summary>
    public const string ShowOnScreens = "automations.showOnScreens";

    /// <summary>See the configuration of automations.</summary>
    public const string ConfigView = "config.automations.view";

    /// <summary>Change the configuration of automations.</summary>
    public const string ConfigEdit = "config.automations.edit";
}

/// <summary>The HTTP endpoints of the automations (spec AUT §11). The documents are edited through the drafts of the configuration.</summary>
public static class AutomationEndpoints
{
    /// <summary>The most values of a list filter.</summary>
    private const int MaxValues = 100;

    /// <summary>Maps the endpoints.</summary>
    /// <param name="endpoints">The route builder.</param>
    /// <returns>The same builder.</returns>
    public static IEndpointRouteBuilder MapAutomationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var automations = endpoints.MapGroup("/api/v1/automations").WithTags("Automations");
        automations.MapGet("/", List).RequirePermission(AutomationPermissions.View).OperationRead().Produces<IReadOnlyList<AutomationDto>>().WithName("Automations_List").WithSummary("The published automations the caller may see");
        automations.MapGet("/documents", ListDocumentsAsync).RequirePermission(AutomationPermissions.ConfigView).ConfigurationEndpoint().WithName("Automations_ListDocuments")
            .WithSummary("The published documents the caller may see in the configuration")
            .Produces<IReadOnlyList<DocumentDto>>();
        automations.MapGet("/documents/{id:guid}", GetDocumentAsync).RequirePermission(AutomationPermissions.ConfigView).ConfigurationEndpoint().WithName("Automations_GetDocument").WithSummary("A published document")
            .Produces<DocumentDto>();
        automations.MapGet("/identities", ListIdentities).RequirePermission(AutomationPermissions.ConfigEdit).ConfigurationEndpoint().WithName("Automations_ListIdentities")
            .WithSummary("The script users an automation can act as")
            .Produces<IReadOnlyList<IdentityDto>>();
        automations.MapPost("/{id:guid}/start", StartAsync).RequirePermission(AutomationPermissions.Run).Produces<StartedDto>(StatusCodes.Status202Accepted).WithName("Automations_Start").WithSummary("Start an automation by hand");
        automations.MapPost("/{id:guid}/hook-secret", MakeHookSecretAsync).RequirePermission(AutomationPermissions.ConfigEdit).ConfigurationEndpoint().Produces<HookSecretDto>().WithName("Automations_MakeHookSecret")
            .WithSummary("Make the secret of a webhook, shown once; an older one counts no more");
        automations.MapPost("/{id:guid}/test", TestAsync).RequirePermission(AutomationPermissions.ConfigEdit).ConfigurationEndpoint().Heavy().Produces<TestDto>().WithName("Automations_Test")
            .WithSummary("Go through an automation, published or not, without doing anything");
        automations.MapPost("/hooks/{id:guid}", TakeHookAsync).AllowAnonymous().WithMetadata(new RequestSizeLimitAttribute(AutomationHooks.MaxBody)).Produces(StatusCodes.Status202Accepted).WithName("Automations_Hook")
            .WithSummary("Start an automation from another system (signature validated)");
        endpoints.MapGet("/api/v1/automation-templates", () => ApiResults.Ok(AutomationTemplates.All)).RequirePermission(AutomationPermissions.ConfigEdit).ConfigurationEndpoint()
            .Produces<IReadOnlyList<AutomationTemplate>>().WithTags("Automations").WithName("AutomationTemplates_List").WithSummary("The templates an automation can be made from");
        var runs = endpoints.MapGroup("/api/v1/automation-runs").WithTags("Automations");
        runs.MapGet("/", ListRunsAsync).RequirePermission(AutomationPermissions.View).WithPaging().OperationRead().Produces<PageDto<AutomationRunDto>>().WithName("AutomationRuns_List").WithSummary("Runs and starts that did not run, the newest first");
        runs.MapGet("/{id:guid}", GetRunAsync).RequirePermission(AutomationPermissions.View).OperationRead().Produces<RunDetailDto>().WithName("AutomationRuns_Get").WithSummary("A run with its steps");
        runs.MapPost("/{id:guid}/cancel", (Guid id, HttpContext http, [FromServices] AutomationControl control, CancellationToken ct) => DoneAsync(control.CancelAsync(AutomationRunId.From(id), CallerOf(http), ct)))
            .RequirePermission(AutomationPermissions.Control).Produces(StatusCodes.Status204NoContent).WithName("AutomationRuns_Cancel").WithSummary("End a run or a start that waits");
        runs.MapPost("/{id:guid}/pause", (Guid id, HttpContext http, [FromServices] AutomationControl control, CancellationToken ct) => DoneAsync(control.HoldAsync(AutomationRunId.From(id), CallerOf(http), ct)))
            .RequirePermission(AutomationPermissions.Control).Produces(StatusCodes.Status204NoContent).WithName("AutomationRuns_Pause").WithSummary("Hold a run: steps under way come to their end, no other begins");
        runs.MapPost("/{id:guid}/resume", (Guid id, HttpContext http, [FromServices] AutomationControl control, CancellationToken ct) => DoneAsync(control.ResumeAsync(AutomationRunId.From(id), CallerOf(http), ct)))
            .RequirePermission(AutomationPermissions.Control).Produces(StatusCodes.Status204NoContent).WithName("AutomationRuns_Resume").WithSummary("Let a run go on that somebody held");
        var tasks = endpoints.MapGroup("/api/v1/automation-tasks").WithTags("Automations");
        tasks.MapGet("/", ListTasks).RequirePermission(AutomationPermissions.Answer).OperationRead().Produces<IReadOnlyList<TaskDto>>().WithName("AutomationTasks_List").WithSummary("The open questions of automations the caller may answer");
        tasks.MapPost("/{run:guid}/{number:int}/answer", (Guid run, int number, AnswerBody? body, HttpContext http, [FromServices] OperatorQuestions questions, CancellationToken ct) =>
            DoneAsync(questions.AnswerAsync(AutomationRunId.From(run), number, body?.Answer, CallerOf(http), ct)))
            .RequirePermission(AutomationPermissions.Answer).Produces(StatusCodes.Status204NoContent).WithName("AutomationTasks_Answer").WithSummary("Answer a question of an automation: the first answer counts");
        endpoints.MapGet("/api/v1/automation-screens/{run:guid}/{number:int}", GetScreen).RequireAuthentication().OperationRead().Produces<ScreenDto>().WithTags("Automations").WithName("AutomationScreens_Get")
            .WithSummary("What an automation shows to the caller now, with the cameras they may see");
        return endpoints;
    }

    /// <summary>A published automation as the configuration sees it.</summary>
    /// <param name="Id">The automation.</param>
    /// <param name="Version">The version in force.</param>
    /// <param name="CanRun">Whether it can run: a device type or right it needs may have changed since it was published.</param>
    /// <param name="Document">The document, word for word.</param>
    internal sealed record DocumentDto(Guid Id, long Version, bool CanRun, JsonElement Document);

    /// <summary>A script user.</summary>
    /// <param name="Id">The user.</param>
    /// <param name="Name">Its name.</param>
    /// <param name="Usable">Whether it is enabled and valid now.</param>
    internal sealed record IdentityDto(Guid Id, string Name, bool Usable);

    private static async Task<IResult> ListDocumentsAsync(HttpContext http, [FromServices] IAutomationStore store, [FromServices] AutomationCatalog catalog, [FromServices] AutomationControl control, CancellationToken ct)
    {
        List<DocumentDto> documents = [];
        foreach (var record in await store.ListAsync(ct).ConfigureAwait(false))
        {
            if (await SeenAsync(http, record, catalog, control, ct).ConfigureAwait(false) is { } document)
            {
                documents.Add(document);
            }
        }

        return ApiResults.Ok(documents);
    }

    private static async Task<IResult> GetDocumentAsync(Guid id, HttpContext http, [FromServices] IAutomationStore store, [FromServices] AutomationCatalog catalog, [FromServices] AutomationControl control,
        CancellationToken ct) =>
        await store.FindAsync(id, ct).ConfigureAwait(false) is { } record && await SeenAsync(http, record, catalog, control, ct).ConfigureAwait(false) is { } document
            ? ApiResults.Ok(document)
            : HttpResults.Problem(Error.NotFound(AutomationErrors.AutomationNotFound, ("id", id)));

    /// <summary>A document for the caller; <see langword="null"/> when they may not see it.</summary>
    private static async Task<DocumentDto?> SeenAsync(HttpContext http, AutomationRecord record, AutomationCatalog catalog, AutomationControl control, CancellationToken ct) =>
        await catalog.InForceAsync(AutomationId.From(record.Id), record.Version, ct).ConfigureAwait(false) is { } live && control.May(http.CurrentUser().UserId, AutomationPermissions.ConfigView, live)
            ? new DocumentDto(record.Id, record.Version, live.Compiled is not null, AutomationDocuments.Of(record).Content)
            : null;

    private static IResult ListIdentities([FromServices] IdentityCheck identities) => ApiResults.Ok(identities.ScriptUsers().Select(u => new IdentityDto(u.Id.Value, u.Name, u.Usable)).ToList());

    /// <summary>The body of <c>hook-secret</c>.</summary>
    internal sealed record HookSecretBody(string? StepUpToken);

    /// <summary>The secret of a webhook.</summary>
    /// <param name="Path">Where to send to.</param>
    /// <param name="Secret">The secret: it cannot be read again.</param>
    internal sealed record HookSecretDto(string Path, string Secret);

    /// <summary>The body of <c>answer</c>.</summary>
    internal sealed record AnswerBody(string? Answer);

    /// <summary>An answer to choose.</summary>
    internal sealed record OptionDto(string Key, LocalizedName Label);

    /// <summary>A question of an automation.</summary>
    /// <param name="Run">The run that asks.</param>
    /// <param name="Number">The number of the step that asks.</param>
    /// <param name="AutomationId">The automation.</param>
    /// <param name="AutomationName">Its name.</param>
    /// <param name="Kind">What it wants: <c>confirm</c> (<c>yes</c> or <c>no</c>), <c>choose</c> (the key of an option) or <c>text</c>.</param>
    /// <param name="Text">The question.</param>
    /// <param name="Options">What to choose from.</param>
    /// <param name="AskedAt">Since when it waits.</param>
    /// <param name="Until">When it stops waiting.</param>
    /// <param name="DeviceId">The device that started the run.</param>
    /// <param name="AlarmId">The alarm that started the run.</param>
    internal sealed record TaskDto(Guid Run, int Number, Guid AutomationId, LocalizedName AutomationName, string Kind, LocalizedName Text, IReadOnlyList<OptionDto> Options, DateTimeOffset AskedAt,
        DateTimeOffset Until, Guid? DeviceId, Guid? AlarmId);

    private static IResult ListTasks(HttpContext http, [FromServices] OperatorQuestions questions, [FromServices] AutomationCatalog catalog) =>
        ApiResults.Ok(questions.For(CallerOf(http)).Select(q => new TaskDto(q.Run.Id.Value, q.Step.Number, q.Run.Automation.Value,
            catalog.All.GetValueOrDefault(q.Run.Automation)?.Automation?.Name ?? LocalizedName.Of(q.Run.Automation.Value.ToString("D")),
            JsonNamingPolicy.CamelCase.ConvertName(q.Question.Kind.ToString()), q.Question.Text, [.. q.Question.Options.Select(o => new OptionDto(o.Key, o.Label))], q.Step.At, q.Step.Until!.Value,
            Of(q.Run, "device"), Of(q.Run, "alarm"))).ToList());

    /// <summary>A camera of a panel.</summary>
    internal sealed record ScreenCameraDto(Guid Id, string Name);

    /// <summary>What an automation shows to the caller.</summary>
    /// <param name="Run">The run.</param>
    /// <param name="Number">The number of the step.</param>
    /// <param name="AutomationId">The automation.</param>
    /// <param name="AutomationName">Its name.</param>
    /// <param name="Text">What stands with the cameras; <see langword="null"/>: nothing.</param>
    /// <param name="Cameras">The cameras the caller may see live now.</param>
    /// <param name="Hidden">How many others there are.</param>
    /// <param name="At">Since when.</param>
    /// <param name="Until">Until when.</param>
    internal sealed record ScreenDto(Guid Run, int Number, Guid AutomationId, LocalizedName AutomationName, string? Text, IReadOnlyList<ScreenCameraDto> Cameras, int Hidden, DateTimeOffset At,
        DateTimeOffset Until);

    private static IResult GetScreen(Guid run, int number, HttpContext http, [FromServices] ScreenPanels panels, [FromServices] AutomationCatalog catalog, [FromServices] SiteTypes site)
    {
        var caller = CallerOf(http);
        if (panels.Find(caller, AutomationRunId.From(run), number) is not { } shown)
        {
            return HttpResults.Problem(Error.NotFound(AutomationErrors.ScreenNotFound));
        }

        // What it does not name counts as well: a camera that is gone.
        List<ScreenCameraDto> cameras = [.. panels.Seen(caller, shown).Select(site.Find).OfType<Watchpoint.Registry.Contracts.Device>().Select(d => new ScreenCameraDto(d.Id.Value, DeviceObject.NameOf(d)))];
        return ApiResults.Ok(new ScreenDto(run, number, shown.Automation.Value, catalog.All.GetValueOrDefault(shown.Automation)?.Automation?.Name ?? LocalizedName.Of(shown.Automation.Value.ToString("D")),
            shown.Text.Length == 0 ? null : shown.Text, cameras, shown.Cameras.Count - cameras.Count, shown.At, shown.Until));
    }

    private static Guid? Of(RunState run, string name) =>
        run.Trigger.TryGetValue(name, out var value) && value.Kind == Kernel.Values.WpValueKind.String && Guid.TryParse(value.AsString(), out var id) ? id : null;

    /// <summary>The body of <c>start</c>.</summary>
    internal sealed record StartBody(JsonElement? Parameters, string? StepUpToken, string? ClientKey);

    /// <summary>The answer of <c>start</c>: the run that was asked for. Whether it runs is in the run a moment later.</summary>
    internal sealed record StartedDto(Guid Run);

    /// <summary>A value to give when starting an automation by hand.</summary>
    internal sealed record ParameterDto(string Name, string Type, bool Required);

    /// <summary>An automation as operators see it.</summary>
    /// <param name="Id">The automation.</param>
    /// <param name="Key">Its key.</param>
    /// <param name="Name">Its name.</param>
    /// <param name="LocationId">Where it belongs; <see langword="null"/>: the whole site.</param>
    /// <param name="Version">The version in force.</param>
    /// <param name="Enabled">Whether it is on.</param>
    /// <param name="Safety">Whether it protects life.</param>
    /// <param name="CanRun">Whether it can run: a device type or right it needs may have changed since it was published.</param>
    /// <param name="Trigger">The kind of its trigger.</param>
    /// <param name="Parameters">What to give when starting it by hand.</param>
    /// <param name="MayStart">Whether the caller can start it by hand.</param>
    /// <param name="NeedsStepUp">Whether starting it needs a fresh proof.</param>
    /// <param name="MayControl">Whether the caller can end its runs.</param>
    internal sealed record AutomationDto(Guid Id, string Key, LocalizedName Name, Guid? LocationId, long Version, bool Enabled, bool Safety, bool CanRun, string Trigger,
        IReadOnlyList<ParameterDto> Parameters, bool MayStart, bool NeedsStepUp, bool MayControl);

    /// <summary>A run, or a start that did not run.</summary>
    /// <param name="Id">The run.</param>
    /// <param name="AutomationId">The automation.</param>
    /// <param name="AutomationName">Its name now, or what it was called then when it is gone.</param>
    /// <param name="Version">The version it runs; <see langword="null"/> for several starts in one entry.</param>
    /// <param name="Status">How it stands.</param>
    /// <param name="Trigger">The kind of its trigger; <see langword="null"/> for several starts in one entry.</param>
    /// <param name="DeviceId">The device that started it.</param>
    /// <param name="AlarmId">The alarm that started it.</param>
    /// <param name="CommandId">The command whose result started it.</param>
    /// <param name="StartedBy">Who started it by hand.</param>
    /// <param name="StartedByName">Their name.</param>
    /// <param name="RequestedAt">When the reason for it happened.</param>
    /// <param name="StartedAt">When it started.</param>
    /// <param name="FinishedAt">When it ended.</param>
    /// <param name="Error">Why it did not succeed or did not run: a code.</param>
    /// <param name="Message">What the flow says at its end.</param>
    /// <param name="MessageLeftOut">Whether there was a message that is not kept, because it could hold personal data.</param>
    /// <param name="Step">The step it ended at.</param>
    /// <param name="Count">How many starts the entry stands for.</param>
    /// <param name="CancelledBy">Who ended it.</param>
    /// <param name="CancelledByName">Their name.</param>
    /// <param name="HeldAt">Since when it is held.</param>
    /// <param name="HeldBy">Who holds it.</param>
    /// <param name="HeldByName">Their name.</param>
    /// <param name="InMaintenance">Whether maintenance holds it.</param>
    /// <param name="CallerRun">The run of another automation that started it.</param>
    internal sealed record AutomationRunDto(Guid Id, Guid AutomationId, LocalizedName AutomationName, long? Version, RunStage Status, string? Trigger, Guid? DeviceId, Guid? AlarmId, Guid? CommandId,
        Guid? StartedBy, string? StartedByName, DateTimeOffset RequestedAt, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt, string? Error, string? Message, bool MessageLeftOut,
        string? Step, int Count, Guid? CancelledBy, string? CancelledByName, DateTimeOffset? HeldAt, Guid? HeldBy, string? HeldByName, bool InMaintenance, Guid? CallerRun);

    /// <summary>A step of a run.</summary>
    /// <param name="Number">Its number in the run.</param>
    /// <param name="Step">The step of the flow.</param>
    /// <param name="Branch">The way it took.</param>
    /// <param name="Error">Why it failed: a code.</param>
    /// <param name="StartedAt">When it started.</param>
    /// <param name="CompletedAt">When it ended; <see langword="null"/>: it is under way.</param>
    /// <param name="CommandId">The command or group it sent.</param>
    /// <param name="CommandGroup">Whether that is a group.</param>
    /// <param name="Succeeded">How many devices did it.</param>
    /// <param name="Failed">How many did not.</param>
    /// <param name="Pictures">The pictures it took, of the cameras the caller may see live now. They may be gone already (VID §10).</param>
    internal sealed record StepDto(int Number, string Step, string? Branch, string? Error, DateTimeOffset StartedAt, DateTimeOffset? CompletedAt, Guid? CommandId, bool CommandGroup,
        int? Succeeded, int? Failed, IReadOnlyList<StepPictureDto> Pictures);

    /// <summary>A picture a step took; its content is at <c>/api/v1/files/{id}</c>.</summary>
    internal sealed record StepPictureDto(Guid FileId, Guid CameraId);

    /// <summary>A run with its steps in their order.</summary>
    /// <param name="Run">The run.</param>
    /// <param name="Steps">The steps begun so far.</param>
    /// <param name="At">The steps it is at now, or that come next when it is held; empty when it has ended.</param>
    internal sealed record RunDetailDto(AutomationRunDto Run, IReadOnlyList<StepDto> Steps, IReadOnlyList<string> At);

    private static Caller CallerOf(HttpContext http)
    {
        var user = http.CurrentUser();
        return new Caller(user.UserId, user.SessionId, user.ClientKind, user.WorkstationId);
    }

    private static IResult List(HttpContext http, [FromServices] AutomationCatalog catalog, [FromServices] AutomationControl control)
    {
        var user = http.CurrentUser().UserId;
        return ApiResults.Ok(catalog.All.Values.Where(a => a.Automation is not null && control.May(user, AutomationPermissions.View, a))
            .OrderBy(a => a.Automation!.Key, StringComparer.Ordinal).Select(a => ToDto(a, a.Automation!, user, control)).ToList());
    }

    private static AutomationDto ToDto(LiveAutomation live, Automation a, UserId user, AutomationControl control)
    {
        var manual = a.Trigger as Trigger.Manual;
        var mayStart = manual is not null && a.Enabled && live.Compiled is not null && control.May(user, AutomationPermissions.Run, live);
        return new AutomationDto(a.Id.Value, a.Key, a.Name, a.Location?.Value, live.Version, a.Enabled, a.Safety, live.Compiled is not null,
            JsonNamingPolicy.CamelCase.ConvertName(a.Trigger.GetType().Name),
            [.. (manual?.Parameters ?? []).Select(p => new ParameterDto(p.Name, GivenValues.NameOf(p.Type), p.Required))],
            mayStart, mayStart && control.NeedsProof(a), control.May(user, AutomationPermissions.Control, live));
    }

    private static async Task<IResult> StartAsync(Guid id, StartBody? body, HttpContext http, [FromServices] AutomationControl control, CancellationToken ct)
    {
        var started = await control.StartAsync(AutomationId.From(id), new StartByHand(body?.Parameters, body?.StepUpToken, body?.ClientKey), CallerOf(http), ct).ConfigureAwait(false);
        return HttpResults.From(started, run => Results.Json(new StartedDto(run.Value), ApiJson.Options, statusCode: StatusCodes.Status202Accepted));
    }

    private static async Task<IResult> MakeHookSecretAsync(Guid id, HookSecretBody? body, HttpContext http, [FromServices] AutomationHooks hooks, CancellationToken ct) =>
        HttpResults.From(await hooks.MakeSecretAsync(AutomationId.From(id), body?.StepUpToken, CallerOf(http), ct).ConfigureAwait(false),
            secret => ApiResults.Ok(new HookSecretDto(AutomationHooks.PathOf(AutomationId.From(id)), secret)));

    /// <summary>The body of <c>test</c>.</summary>
    /// <param name="Document">The document to go through; without it the published one.</param>
    /// <param name="Trigger">The values of <c>trigger</c>: <c>device</c>, and what the trigger gives (<c>payload</c>, <c>parameters</c>, …).</param>
    /// <param name="Steps">What steps give, by step; the others do what they should.</param>
    /// <param name="SampleRecordId">An event of the past that the caller may see, instead of <paramref name="Trigger"/>.</param>
    internal sealed record TestBody(JsonElement? Document, JsonElement? Trigger, IReadOnlyDictionary<string, TestStepBody>? Steps, Guid? SampleRecordId = null);

    /// <summary>What a step gives in a dry run.</summary>
    /// <param name="Outcome"><c>succeeded</c>, <c>failed</c> or <c>timedOut</c>.</param>
    /// <param name="Answer">The answer to its question.</param>
    internal sealed record TestStepBody(TrialOutcome Outcome, string? Answer);

    /// <summary>A dry run.</summary>
    /// <param name="Problems">What is wrong with the automation.</param>
    /// <param name="Run">What happened; <see langword="null"/>: it cannot run.</param>
    internal sealed record TestDto(IReadOnlyList<TestProblemDto> Problems, TestRunDto? Run);

    /// <summary>A problem of the document.</summary>
    internal sealed record TestProblemDto(string Severity, string Code, IReadOnlyDictionary<string, object?> Args, string? Path);

    /// <summary>What happened in a dry run, on its own clock.</summary>
    /// <param name="Status">How it ended.</param>
    /// <param name="Error">Why it did not succeed.</param>
    /// <param name="Message">What the flow says at its end.</param>
    /// <param name="StartedAt">When it began.</param>
    /// <param name="FinishedAt">When it ended.</param>
    /// <param name="Steps">The first 1,000 steps.</param>
    /// <param name="StepCount">All steps.</param>
    /// <param name="FailureAlarm">The alarm it would have raised because it failed.</param>
    /// <param name="Assumed">What was supposed, because the request did not say it.</param>
    internal sealed record TestRunDto(RunStage Status, string? Error, string? Message, DateTimeOffset StartedAt, DateTimeOffset FinishedAt, IReadOnlyList<TestStepDto> Steps, int StepCount,
        TestEffectDto? FailureAlarm, IReadOnlyList<TestAssumptionDto> Assumed);

    /// <summary>Something a dry run supposed.</summary>
    /// <param name="What"><c>step</c>: it did what it should, or nobody answered; <c>triggerValue</c>: the flow asks for it and it is empty; <c>triggerCondition</c>: it holds; <c>calendar</c>: it does not
    /// exist and is never active; <c>deviceState</c>: it stays as it is now.</param>
    /// <param name="Name">The step, value or calendar.</param>
    internal sealed record TestAssumptionDto(TrialSubject What, string? Name);

    /// <summary>A step of a dry run.</summary>
    /// <param name="Number">Its number.</param>
    /// <param name="Step">The step.</param>
    /// <param name="StartedAt">When it began.</param>
    /// <param name="CompletedAt">When it ended; <see langword="null"/>: the run ended first.</param>
    /// <param name="Branch">The branch it took.</param>
    /// <param name="Error">Why it failed.</param>
    /// <param name="Cause">The step in its flows that failed.</param>
    /// <param name="Values">What it gave the flow.</param>
    /// <param name="Effects">What it would have done.</param>
    internal sealed record TestStepDto(int Number, string Step, DateTimeOffset StartedAt, DateTimeOffset? CompletedAt, string? Branch, string? Error, string? Cause,
        IReadOnlyDictionary<string, string> Values, IReadOnlyList<TestEffectDto> Effects);

    /// <summary>What a step would have done.</summary>
    /// <param name="Kind"><c>command</c>, <c>raiseAlarm</c>, <c>changeAlarm</c>, <c>message</c>, <c>question</c>, <c>startAutomation</c>, <c>snapshot</c>, <c>bookmark</c> or <c>showOnScreens</c>.</param>
    internal sealed record TestEffectDto(string Kind)
    {
        /// <summary>Gets the command.</summary>
        public string? Command { get; init; }

        /// <summary>Gets its arguments, or the parameters of the automation to start.</summary>
        public JsonElement? Arguments { get; init; }

        /// <summary>Gets how many devices take the command.</summary>
        public int? DeviceCount { get; init; }

        /// <summary>Gets how many refuse it: the identity has no right there, or they do not know it, or it may not see them.</summary>
        public int? RefusedCount { get; init; }

        /// <summary>Gets the first 100 devices, those that refuse it first.</summary>
        public IReadOnlyList<TestDeviceDto>? Devices { get; init; }

        /// <summary>Gets the device of an alarm.</summary>
        public Guid? DeviceId { get; init; }

        /// <summary>Gets the alarm that changes.</summary>
        public Guid? AlarmId { get; init; }

        /// <summary>Gets what happens to it: <c>priority</c>, <c>comment</c> or <c>close</c>.</summary>
        public string? Change { get; init; }

        /// <summary>Gets the automation to start.</summary>
        public Guid? AutomationId { get; init; }

        /// <summary>Gets the subject of a message.</summary>
        public string? Subject { get; init; }

        /// <summary>Gets the text.</summary>
        public string? Text { get; init; }

        /// <summary>Gets the priority.</summary>
        public string? Priority { get; init; }

        /// <summary>Gets how long cameras are shown, in seconds.</summary>
        public int? Seconds { get; init; }

        /// <summary>Gets at which workstations cameras are shown.</summary>
        public IReadOnlyList<Guid>? Workstations { get; init; }

        /// <summary>Gets who gets the message, or sees the cameras.</summary>
        public MessageRecipients? To { get; init; }
    }

    /// <summary>A device a command would go to; without a name when the identity may not see it, or it does not exist.</summary>
    internal sealed record TestDeviceDto(Guid Id, string? Name, bool Refuses);

    private static async Task<IResult> TestAsync(Guid id, TestBody? body, HttpContext http, [FromServices] DryRuns runs, [FromServices] IEventReader events, CancellationToken ct)
    {
        JournalEvent? sample = null;
        if (body?.SampleRecordId is { } record && !(await events.FindAsync(http.CurrentUser(), record, ct).ConfigureAwait(false)).TryGetValue(out sample, out var error))
        {
            return HttpResults.Problem(error);
        }

        return HttpResults.From(
            runs.Test(AutomationId.From(id), new TrialRequest(body?.Document is { ValueKind: not JsonValueKind.Null } document ? document : null, body?.Trigger,
                (body?.Steps ?? new Dictionary<string, TestStepBody>()).ToDictionary(s => s.Key, s => new TrialAnswer(s.Value.Outcome, s.Value.Answer), StringComparer.Ordinal), sample),
                http.CurrentUser().UserId, ct),
            tested => ApiResults.Ok(new TestDto([.. tested.Problems.Select(p => new TestProblemDto(p.Severity == ProblemSeverity.Error ? "error" : "warning", p.Code, p.Args, p.Path))],
                tested.Trial is { } trial ? ToDto(trial) : null)));
    }

    private static TestRunDto ToDto(Trial trial) => new(Enum.Parse<RunStage>(trial.Status.ToString()), trial.Error, trial.Message, trial.StartedAt, trial.EndedAt,
        [.. trial.Steps.Select(s => new TestStepDto(s.Number, s.Id, s.StartedAt, s.EndedAt, s.Branch, s.Error, s.Cause, s.Values.ToDictionary(v => v.Key, v => FlowContext.TextOf(v.Value)),
            [.. s.Effects.Select(ToDto)]))],
        trial.StepCount, trial.Alarm is { } alarm ? ToDto(new EffectRequest.Raise(alarm)) : null, [.. trial.Assumed.Select(a => new TestAssumptionDto(a.What, a.Name))]);

    private static TestEffectDto ToDto(TrialEffect effect) => effect switch
    {
        TrialEffect.Command c => new TestEffectDto("command")
        {
            Command = c.Request.Path.Value,
            Arguments = c.Request.Arguments,
            Priority = c.Request.Priority is { } priority ? JsonNamingPolicy.CamelCase.ConvertName(priority.ToString()) : null,
            DeviceCount = c.Devices.Count,
            RefusedCount = c.Refused.Count,
            Devices = [.. c.Refused.Select(d => new TestDeviceDto(d.Id.Value, d.Name, true)).Concat(c.Devices.Select(d => new TestDeviceDto(d.Id.Value, DeviceObject.NameOf(d), false)))
                .Take(100)],
        },
        TrialEffect.Asks a => new TestEffectDto("question") { Text = a.Asked.Text.Default },
        TrialEffect.Films f => ToDto(f.Request) with
        {
            DeviceCount = f.Cameras.Allowed.Count,
            RefusedCount = f.Cameras.Refused.Count,
            Devices = [.. f.Cameras.Refused.Select(d => new TestDeviceDto(d.Value, null, true)), .. f.Cameras.Allowed.Select(d => new TestDeviceDto(d.Id.Value, DeviceObject.NameOf(d), false))],
        },
        TrialEffect.Other o => ToDto(o.Request),
        _ => throw new InvalidOperationException(effect.GetType().Name),
    };

    private static TestEffectDto ToDto(EffectRequest request) => request switch
    {
        EffectRequest.Raise r => new TestEffectDto("raiseAlarm") { Text = r.Alarm.Text, Priority = r.Alarm.Priority.ToString(CultureInfo.InvariantCulture), DeviceId = r.Alarm.Device?.Value },
        EffectRequest.Change c => new TestEffectDto("changeAlarm")
        {
            AlarmId = c.What.Alarm.Value,
            Change = JsonNamingPolicy.CamelCase.ConvertName(c.What.Kind.ToString()),
            Priority = c.What.Priority?.ToString(CultureInfo.InvariantCulture),
            Text = c.What.Text,
        },
        EffectRequest.Send s => new TestEffectDto("message")
        {
            Subject = s.Message.Subject,
            Text = s.Message.Text,
            Priority = JsonNamingPolicy.CamelCase.ConvertName(s.Message.Priority.ToString()),
            To = s.Message.To,
        },
        EffectRequest.Start s => new TestEffectDto("startAutomation") { AutomationId = s.Automation.Value, Arguments = s.Parameters },
        EffectRequest.Photograph p => new TestEffectDto("snapshot") { AlarmId = p.Alarm?.Value },
        EffectRequest.Mark m => new TestEffectDto("bookmark") { Text = m.Text },
        EffectRequest.Show s => new TestEffectDto("showOnScreens")
        {
            Text = s.Text.Length == 0 ? null : s.Text,
            To = new MessageRecipients(s.To.Users, s.To.Groups, [], []),
            Workstations = s.To.Workstations,
            Seconds = (int)s.Duration.TotalSeconds,
        },
        _ => throw new InvalidOperationException(request.GetType().Name),
    };

    private static async Task<IResult> TakeHookAsync(Guid id, HttpContext http, [FromServices] AutomationHooks hooks, CancellationToken ct)
    {
        using var body = new MemoryStream();
        await http.Request.Body.CopyToAsync(body, ct).ConfigureAwait(false);
        return HttpResults.From(await hooks.TakeAsync(AutomationId.From(id), http.Request.Headers[HookSignature.Header].FirstOrDefault(), body.ToArray(), ct).ConfigureAwait(false),
            () => Results.StatusCode(StatusCodes.Status202Accepted));
    }

    private static async Task<IResult> DoneAsync(Task<Result> change) => HttpResults.From(await change.ConfigureAwait(false), () => Results.NoContent());

    private static async Task<IResult> ListRunsAsync(HttpContext http, [FromServices] AutomationCatalog catalog, [FromServices] AutomationControl control,
        [FromServices] IRunHistoryStore history, [FromServices] IUserNames names, CancellationToken ct)
    {
        if (!http.Paging().TryGetValue(out var paging, out var error))
        {
            return HttpResults.Problem(error);
        }

        var q = new QueryReader(http.Request.Query);
        var wanted = q.Many("automation", "uuid", MaxValues, QueryReader.Uuid);
        var statuses = q.Many("status", "runStatus", MaxValues, QueryReader.Name<RunStage>);
        var from = q.One("from", "date-time", Time);
        var to = q.One("to", "date-time", Time);
        if (q.Errors.Count > 0)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed(q.Errors));
        }

        // Whoever sees the whole site also sees the runs of automations that are gone.
        var user = http.CurrentUser().UserId;
        IReadOnlyCollection<Guid>? visible = control.May(user, AutomationPermissions.View, null) ? wanted
            : [.. catalog.All.Values.Where(a => control.May(user, AutomationPermissions.View, a)).Select(a => a.Id.Value).Where(a => wanted?.Contains(a) != false)];
        var page = await history.QueryAsync(new RunQuery(visible, statuses, from, to), paging.Page, ct).ConfigureAwait(false);
        return HttpResults.From(page, p => ApiResults.Page([.. p.Items.Select(r => ToDto(r, catalog, names))], p.NextCursor));
    }

    private static async Task<IResult> GetRunAsync(Guid id, HttpContext http, [FromServices] AutomationCatalog catalog, [FromServices] AutomationControl control,
        [FromServices] RunStore runs, [FromServices] IUserNames names, [FromServices] CameraFinder cameras, CancellationToken ct)
    {
        var known = await control.FindAsync(AutomationRunId.From(id), ct).ConfigureAwait(false);
        var run = known?.Run;
        return run is not null && control.May(http.CurrentUser().UserId, AutomationPermissions.View, catalog.All.GetValueOrDefault(AutomationId.From(run.AutomationId)))
            ? ApiResults.Ok(new RunDetailDto(ToDto(run, catalog, names), [.. (known?.Steps ?? []).Select(s =>
                new StepDto(s.Number, s.Step, s.Branch, s.Error, s.StartedAt, s.CompletedAt, s.CommandId, s.CommandGroup, s.Succeeded, s.Failed,
                    [.. RunPictures.Read(s.Pictures).Where(p => cameras.May(http.CurrentUser().UserId, CameraFinder.Live, p.Camera)).Select(p => new StepPictureDto(p.File.Value, p.Camera.Value))]))],
                runs.Find(AutomationRunId.From(id))?.Places ?? []))
            : HttpResults.Problem(Error.NotFound(AutomationErrors.RunNotFound, ("id", id)));
    }

    private static DateTimeOffset? Time(string text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time) ? time : null;

    private static AutomationRunDto ToDto(RunRow r, AutomationCatalog catalog, IUserNames names) => new(r.Id, r.AutomationId,
        catalog.All.GetValueOrDefault(AutomationId.From(r.AutomationId))?.Automation?.Name ?? LocalizedName.Of(r.Name), r.Version, r.Status, r.Kind, r.DeviceId, r.AlarmId, r.CommandId,
        r.StartedBy, Name(names, r.StartedBy), r.RequestedAt, r.StartedAt, r.FinishedAt, r.Error, r.Message, r.MessageLeftOut, r.Step, r.Count, r.CancelledBy, Name(names, r.CancelledBy),
        r.HeldAt, r.HeldBy, Name(names, r.HeldBy), r.InMaintenance, r.CallerRun);

    private static string? Name(IUserNames names, Guid? user) => names.NameOf(user is { } id ? UserId.From(id) : null);
}
