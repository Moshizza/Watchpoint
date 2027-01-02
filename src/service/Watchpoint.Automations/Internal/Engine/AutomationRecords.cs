using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Json;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Automations.Internal.Engine;

/// <summary>
/// Body of <c>automation.startRequested</c> (spec AUT §6): a trigger that matched, in <c>WP_LOG</c>, or somebody who starts it, in <c>WP_AUT</c>. The record's id is the id
/// of the run.
/// </summary>
/// <param name="Automation">The automation.</param>
/// <param name="Version">The version whose trigger matched.</param>
/// <param name="At">When the reason happened, for the age of the start.</param>
/// <param name="Trigger">The values of <c>trigger</c>.</param>
/// <param name="Cause">The run whose command led here, if one did.</param>
/// <param name="By">Who starts it by hand.</param>
/// <param name="ClientKey">What the client calls this start: asked for twice, it runs once.</param>
internal sealed record StartRequestedBody(AutomationId Automation, long Version, DateTimeOffset At, IReadOnlyDictionary<string, WpValue> Trigger, AutomationRunId? Cause = null,
    UserId? By = null, string? ClientKey = null);

/// <summary>Body of <c>automation.cancelRequested</c>: somebody ends a run, or a start that waits.</summary>
/// <param name="Run">The run.</param>
/// <param name="By">Who.</param>
internal sealed record CancelRequestedBody(AutomationRunId Run, UserId By);

/// <summary>What a run starts with.</summary>
/// <param name="Run">The run.</param>
/// <param name="Automation">The automation.</param>
/// <param name="Version">The version whose trigger matched; the run stays on it.</param>
/// <param name="RequestedAt">When the reason happened.</param>
/// <param name="Chain">The automations whose commands led here, the first one first.</param>
/// <param name="Key">The value runs of the automation are told apart by.</param>
/// <param name="Trigger">The values of <c>trigger</c>.</param>
/// <param name="Script">The script that led to it.</param>
internal sealed record RunStart(AutomationRunId Run, AutomationId Automation, long Version, DateTimeOffset RequestedAt, IReadOnlyList<AutomationId> Chain, string? Key,
    IReadOnlyDictionary<string, WpValue> Trigger, ScriptCause? Script = null);

/// <summary>Body of <c>automation.runStarted</c>.</summary>
/// <param name="Start">What it starts with.</param>
/// <param name="Vars">The variables at the start.</param>
/// <param name="First">The first step.</param>
/// <param name="Request">The sequence of the request in <c>WP_LOG</c>; 0 for a start that waited in the queue.</param>
internal sealed record RunStartedBody(RunStart Start, IReadOnlyDictionary<string, WpValue> Vars, string? First, long Request);

/// <summary>Body of <c>automation.runQueued</c>.</summary>
/// <param name="Start">What it will start with.</param>
/// <param name="Request">The sequence of the request in <c>WP_LOG</c>.</param>
internal sealed record RunQueuedBody(RunStart Start, long Request);

/// <summary>Body of <c>automation.startSkipped</c>: a start that does not run, or several of them for the same reason.</summary>
/// <param name="Automation">The automation.</param>
/// <param name="Reason">Why: a code.</param>
/// <param name="Request">The sequence of the (last) request in <c>WP_LOG</c>; 0 for one that waited in the queue.</param>
/// <param name="At">When the reason for the (first) start happened.</param>
/// <param name="Count">How many.</param>
/// <param name="Run">The run it would have been; <see langword="null"/> when there are several.</param>
/// <param name="Version">Its version.</param>
/// <param name="Trigger">Its values of <c>trigger</c>.</param>
internal sealed record StartSkippedBody(AutomationId Automation, string Reason, long Request, DateTimeOffset At, int Count = 1, AutomationRunId? Run = null, long? Version = null,
    IReadOnlyDictionary<string, WpValue>? Trigger = null);

/// <summary>Body of <c>automation.stepStarted</c>: written before a step has an effect, waits, or goes through the flows it holds.</summary>
/// <param name="Run">The run.</param>
/// <param name="Number">The number of the step in the run, from 1.</param>
/// <param name="Step">The step.</param>
/// <param name="Log">What <c>WP_LOG</c> was read up to.</param>
/// <param name="System">Where <c>WP_SYS</c> ended.</param>
/// <param name="Strand">The flow the step is in; <see langword="null"/>: that of the automation.</param>
/// <param name="Until">When a step that waits stops waiting.</param>
/// <param name="Opens">The first steps of the flows it holds, by the key of the flow.</param>
/// <param name="Question">What it asks people, as they see it.</param>
internal sealed record StepStartedBody(AutomationRunId Run, int Number, string Step, long Log, long System, string? Strand = null, DateTimeOffset? Until = null,
    IReadOnlyDictionary<string, string>? Opens = null, Question? Question = null);

/// <summary>What a step asks people: with its values, so that every node can show it.</summary>
/// <param name="Audience">Who may answer.</param>
/// <param name="Kind">What kind of answer it wants.</param>
/// <param name="Text">The question.</param>
/// <param name="Options">What to choose from.</param>
internal sealed record Question(QuestionAudience Audience, QuestionKind Kind, LocalizedName Text, IReadOnlyList<QuestionOption> Options);

/// <summary>Body of <c>automation.taskAnswered</c>: the first one counts.</summary>
/// <param name="Run">The run.</param>
/// <param name="Number">The number of the step that asks.</param>
/// <param name="By">Who answers.</param>
/// <param name="Name">Their name, for the flow.</param>
/// <param name="Answer">The answer.</param>
internal sealed record TaskAnsweredBody(AutomationRunId Run, int Number, UserId By, string Name, string Answer);

/// <summary>Body of <c>automation.roundStarted</c>: a flow that is repeated begins once more.</summary>
/// <param name="Run">The run.</param>
/// <param name="Strand">The flow.</param>
/// <param name="Round">Which time it is.</param>
/// <param name="First">Its first step.</param>
internal sealed record RoundStartedBody(AutomationRunId Run, string Strand, int Round, string First);

/// <summary>Body of <c>automation.runHeld</c>: no step of the run begins until it is resumed.</summary>
/// <param name="Run">The run.</param>
/// <param name="By">Who holds it; <see langword="null"/>: maintenance.</param>
internal sealed record RunHeldBody(AutomationRunId Run, UserId? By);

/// <summary>Body of <c>automation.runResumed</c>.</summary>
/// <param name="Run">The run.</param>
/// <param name="By">Who resumes what somebody held; <see langword="null"/>: the maintenance is over.</param>
internal sealed record RunResumedBody(AutomationRunId Run, UserId? By);

/// <summary>Body of <c>automation.commandSent</c>.</summary>
/// <param name="Run">The run.</param>
/// <param name="Number">The number of the step.</param>
/// <param name="Command">The command or group.</param>
internal sealed record CommandSentBody(AutomationRunId Run, int Number, SentCommand Command);

/// <summary>Body of <c>automation.screensShown</c>: a step shows cameras to people. The first one of a step counts.</summary>
/// <param name="Run">The run.</param>
/// <param name="Number">The number of the step.</param>
/// <param name="Automation">The automation.</param>
/// <param name="Text">What stands with them.</param>
/// <param name="Cameras">The cameras the identity may see.</param>
/// <param name="To">Who sees them.</param>
/// <param name="At">Since when.</param>
/// <param name="Until">Until when.</param>
/// <param name="Reached">How many sessions of theirs were open.</param>
internal sealed record ScreensShownBody(AutomationRunId Run, int Number, AutomationId Automation, string Text, IReadOnlyList<DeviceId> Cameras, QuestionAudience To, DateTimeOffset At,
    DateTimeOffset Until, int Reached);

/// <summary>Body of <c>automation.stepCompleted</c>.</summary>
/// <param name="Run">The run.</param>
/// <param name="Number">The number of the step.</param>
/// <param name="Step">The step.</param>
/// <param name="Next">The step after it.</param>
/// <param name="Branch">The branch it took.</param>
/// <param name="Error">Why it failed, when the flow goes on all the same.</param>
/// <param name="Vars">The variables it changed.</param>
/// <param name="Results">What it counted.</param>
/// <param name="Strand">The flow the step is in; <see langword="null"/>: that of the automation.</param>
/// <param name="Stopped">The steps in the flows it holds that end with it.</param>
/// <param name="Cause">The step in the flows it holds that failed.</param>
internal sealed record StepCompletedBody(AutomationRunId Run, int Number, string Step, string? Next, string? Branch, string? Error, IReadOnlyDictionary<string, WpValue> Vars,
    IReadOnlyDictionary<string, WpValue> Results, string? Strand = null, IReadOnlyList<StoppedStep>? Stopped = null, string? Cause = null);

/// <summary>Body of <c>automation.runFinished</c>.</summary>
/// <param name="Run">The run.</param>
/// <param name="Status">How it ended.</param>
/// <param name="Error">Why it did not succeed.</param>
/// <param name="Message">What the flow says.</param>
/// <param name="Step">The step it ended at.</param>
/// <param name="Personal">Whether the message can hold personal data: then it is not kept longer than the log (§7.1).</param>
internal sealed record RunFinishedBody(AutomationRunId Run, RunStatus Status, string? Error, string? Message, string? Step, bool Personal = false);

/// <summary>Body of <c>automation.requestsRead</c>: how far the requests were looked at, when no start says so.</summary>
/// <param name="Request">The sequence in <c>WP_LOG</c>.</param>
/// <param name="Generation">Which <c>WP_LOG</c> it is (PIP §5.6).</param>
internal sealed record RequestsReadBody(long Request, int Generation);

/// <summary>The records of the automations: the request of a trigger in <c>WP_LOG</c>, all others in <c>WP_AUT</c>.</summary>
internal static class AutomationRecords
{
    /// <summary>A trigger matched, or somebody starts it.</summary>
    public const string StartRequested = "automation.startRequested";

    /// <summary>Somebody ends a run.</summary>
    public const string CancelRequested = "automation.cancelRequested";

    /// <summary>A run started.</summary>
    public const string RunStarted = "automation.runStarted";

    /// <summary>A start waits for another run to end.</summary>
    public const string RunQueued = "automation.runQueued";

    /// <summary>A start does not run.</summary>
    public const string StartSkipped = "automation.startSkipped";

    /// <summary>A step shows cameras to people.</summary>
    public const string ScreensShown = "automation.screensShown";

    /// <summary>A step is about to have an effect.</summary>
    public const string StepStarted = "automation.stepStarted";

    /// <summary>Somebody answered the question of a step.</summary>
    public const string TaskAnswered = "automation.taskAnswered";

    /// <summary>A flow that is repeated begins once more.</summary>
    public const string RoundStarted = "automation.roundStarted";

    /// <summary>A run does not go on for the moment.</summary>
    public const string RunHeld = "automation.runHeld";

    /// <summary>A run goes on.</summary>
    public const string RunResumed = "automation.runResumed";

    /// <summary>The command service took a command.</summary>
    public const string CommandSent = "automation.commandSent";

    /// <summary>A step is done.</summary>
    public const string StepCompleted = "automation.stepCompleted";

    /// <summary>A run ended.</summary>
    public const string RunFinished = "automation.runFinished";

    /// <summary>How far the requests were looked at.</summary>
    public const string RequestsRead = "automation.requestsRead";

    /// <summary>Gets the JSON of the records.</summary>
    public static JsonSerializerOptions Json { get; } = WatchpointJson.Create(JsonProfile.Log, AutomationJsonContext.Default);

    /// <summary>Makes the records known to the log.</summary>
    /// <param name="registry">The registry of record kinds.</param>
    public static void Register(ILogRecordTypeRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(StartRequested, 1, Info<StartRequestedBody>());
        registry.Register(CancelRequested, 1, Info<CancelRequestedBody>());
        registry.Register(RunStarted, 1, Info<RunStartedBody>());
        registry.Register(RunQueued, 1, Info<RunQueuedBody>());
        registry.Register(StartSkipped, 1, Info<StartSkippedBody>());
        registry.Register(StepStarted, 1, Info<StepStartedBody>());
        registry.Register(TaskAnswered, 1, Info<TaskAnsweredBody>());
        registry.Register(RoundStarted, 1, Info<RoundStartedBody>());
        registry.Register(RunHeld, 1, Info<RunHeldBody>());
        registry.Register(RunResumed, 1, Info<RunResumedBody>());
        registry.Register(CommandSent, 1, Info<CommandSentBody>());
        registry.Register(ScreensShown, 1, Info<ScreensShownBody>());
        registry.Register(StepCompleted, 1, Info<StepCompletedBody>());
        registry.Register(RunFinished, 1, Info<RunFinishedBody>());
        registry.Register(RequestsRead, 1, Info<RequestsReadBody>());
    }

    /// <summary>The JSON of a type of the records or the snapshot.</summary>
    /// <typeparam name="T">The type.</typeparam>
    /// <returns>Its metadata.</returns>
    public static JsonTypeInfo<T> Info<T>() => (JsonTypeInfo<T>)Json.GetTypeInfo(typeof(T));

    /// <summary>
    /// The run a trigger record starts: made from the record and the automation, so that a record handled twice (a replay, another node) asks for the
    /// same run twice. A UUIDv7 with the time of the record.
    /// </summary>
    /// <param name="automation">The automation.</param>
    /// <param name="record">The trigger record.</param>
    /// <returns>The run.</returns>
    public static AutomationRunId RunOf(AutomationId automation, LogEnvelope record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return RunOf(automation, record.Id.ToString("N"), record.Ts);
    }

    /// <summary>The run a reason starts that is no record: made from the reason, its time and the automation, for the same purpose.</summary>
    /// <param name="automation">The automation.</param>
    /// <param name="reason">The reason; of the same automation, two reasons at the same time are different texts.</param>
    /// <param name="at">When.</param>
    /// <returns>The run.</returns>
    public static AutomationRunId RunOf(AutomationId automation, string reason, DateTimeOffset at)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{automation.Value:N}|{reason}"));
        var bytes = new byte[16];
        var ms = at.ToUnixTimeMilliseconds();
        for (var i = 0; i < 6; i++)
        {
            bytes[i] = (byte)(ms >> (8 * (5 - i)));
        }

        hash.AsSpan(0, 10).CopyTo(bytes.AsSpan(6));
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x70);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return AutomationRunId.From(new Guid(bytes, bigEndian: true));
    }
}

/// <summary>Source-generated JSON of the automation records.</summary>
[JsonSerializable(typeof(StartRequestedBody))]
[JsonSerializable(typeof(CancelRequestedBody))]
[JsonSerializable(typeof(RunStartedBody))]
[JsonSerializable(typeof(RunQueuedBody))]
[JsonSerializable(typeof(StartSkippedBody))]
[JsonSerializable(typeof(StepStartedBody))]
[JsonSerializable(typeof(TaskAnsweredBody))]
[JsonSerializable(typeof(RoundStartedBody))]
[JsonSerializable(typeof(RunHeldBody))]
[JsonSerializable(typeof(RunResumedBody))]
[JsonSerializable(typeof(CommandSentBody))]
[JsonSerializable(typeof(ScreensShownBody))]
[JsonSerializable(typeof(StepCompletedBody))]
[JsonSerializable(typeof(RunFinishedBody))]
[JsonSerializable(typeof(RequestsReadBody))]
[JsonSerializable(typeof(EngineSnapshot))]
internal sealed partial class AutomationJsonContext : JsonSerializerContext;
