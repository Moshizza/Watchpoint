using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Automations.Internal.History;

/// <summary>
/// Turns the records of <c>WP_AUT</c> into rows (spec AUT §7.6). A record that was applied before, or does not follow, changes nothing: the log can be read again
/// from an earlier place. No value that a trigger or variable carried goes into a row.
/// </summary>
/// <param name="runs">The rows of the runs the records name, those there are.</param>
/// <param name="steps">Their steps.</param>
/// <param name="nameOf">The name of an automation now.</param>
internal sealed class RunFold(IEnumerable<RunRow> runs, IEnumerable<RunStepRow> steps, Func<AutomationId, string> nameOf)
{
    private readonly Dictionary<Guid, RunRow> _runs = runs.ToDictionary(r => r.Id);
    private readonly Dictionary<(Guid, int), RunStepRow> _steps = steps.ToDictionary(s => (s.RunId, s.Number));

    /// <summary>Gets the runs that are new.</summary>
    public List<RunRow> NewRuns { get; } = [];

    /// <summary>Gets the steps that are new.</summary>
    public List<RunStepRow> NewSteps { get; } = [];

    /// <summary>The row a record is about.</summary>
    /// <param name="record">The record.</param>
    /// <returns>Its id.</returns>
    public static Guid RowOf(LogRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return record.Envelope.Corr.AutomationRun?.Value ?? record.Envelope.Id;
    }

    /// <summary>Applies a record.</summary>
    /// <param name="record">The record.</param>
    /// <param name="registry">The record kinds.</param>
    public void Apply(LogRecord record, ILogRecordTypeRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(registry);
        var e = record.Envelope;
        switch (e.Kind)
        {
            case AutomationRecords.StartRequested when record.BodyAs<StartRequestedBody>(registry) is var body:
                if (!_runs.ContainsKey(RowOf(record)))
                {
                    Add(RowOf(record), body.Automation, body.Version, body.At, body.Trigger, RunStage.Requested).StartedBy = body.By?.Value;
                }

                break;
            case AutomationRecords.CancelRequested when record.BodyAs<CancelRequestedBody>(registry) is var body:
                if (Unfinished(body.Run) is { } cancelled)
                {
                    cancelled.CancelledBy ??= body.By.Value;
                }

                break;
            case AutomationRecords.RunQueued when record.BodyAs<RunQueuedBody>(registry) is { Start: var start }:
                if (Of(start) is { StartedAt: null, FinishedAt: null } queued)
                {
                    queued.Status = RunStage.Queued;
                }

                break;
            case AutomationRecords.RunStarted when record.BodyAs<RunStartedBody>(registry) is { Start: var start }:
                if (Of(start) is { StartedAt: null, FinishedAt: null } started)
                {
                    (started.Status, started.StartedAt) = (RunStage.Running, e.Ts);
                }

                break;
            case AutomationRecords.StartSkipped when record.BodyAs<StartSkippedBody>(registry) is var body:
                Skipped(RowOf(record), body, e.Ts);
                break;
            case AutomationRecords.StepStarted when record.BodyAs<StepStartedBody>(registry) is var body:
                if (Unfinished(body.Run) is not null)
                {
                    Step(body.Run, body.Number, body.Step, e.Ts);
                }

                break;
            case AutomationRecords.RunHeld when record.BodyAs<RunHeldBody>(registry) is var body:
                if (Unfinished(body.Run) is { } held)
                {
                    held.HeldAt = held.Status == RunStage.Held ? held.HeldAt : e.Ts;
                    held.Status = RunStage.Held;
                    (held.HeldBy, held.InMaintenance) = body.By is { } by ? (by.Value, held.InMaintenance) : (held.HeldBy, true);
                }

                break;
            case AutomationRecords.RunResumed when record.BodyAs<RunResumedBody>(registry) is var body:
                if (Unfinished(body.Run) is { Status: RunStage.Held } resumed)
                {
                    (resumed.HeldBy, resumed.InMaintenance) = body.By is null ? (resumed.HeldBy, false) : (null, resumed.InMaintenance);
                    if (resumed is { HeldBy: null, InMaintenance: false })
                    {
                        (resumed.Status, resumed.HeldAt) = (RunStage.Running, null);
                    }
                }

                break;
            case AutomationRecords.CommandSent when record.BodyAs<CommandSentBody>(registry) is var body:
                if (_steps.GetValueOrDefault((body.Run.Value, body.Number)) is { CompletedAt: null } sent)
                {
                    (sent.CommandId, sent.CommandGroup) = (body.Command.Id.Value, body.Command.Group);
                }

                break;
            case AutomationRecords.StepCompleted when record.BodyAs<StepCompletedBody>(registry) is var body:
                if (Unfinished(body.Run) is not null && Step(body.Run, body.Number, body.Step, e.Ts) is { CompletedAt: null } done)
                {
                    (done.CompletedAt, done.Branch, done.Error) = (e.Ts, body.Branch, body.Error);
                    // The counts of a step that failed inside of a try are those of that step.
                    var counted = body.Cause is null ? done : null;
                    foreach (var stopped in body.Stopped ?? [])
                    {
                        if (_steps.GetValueOrDefault((body.Run.Value, stopped.Number)) is { CompletedAt: null } step)
                        {
                            (step.CompletedAt, step.Error) = (e.Ts, stopped.Error);
                            counted ??= step.Step == body.Cause ? step : null;
                        }
                    }

                    if (counted is not null)
                    {
                        (counted.Succeeded, counted.Failed) = (Count(body.Results, "succeeded") ?? Count(body.Results, "taken") ?? Count(body.Results, "marked"), Count(body.Results, "failed"));
                        counted.Pictures = body.Results.TryGetValue(RunPictures.Key, out var pictures) ? pictures.AsString() : null;
                    }
                }

                break;
            case AutomationRecords.RunFinished when record.BodyAs<RunFinishedBody>(registry) is var body:
                Finished(body, e.Ts);
                break;
        }
    }

    private static int? Count(IReadOnlyDictionary<string, WpValue> results, string name) => results.TryGetValue(name, out var value) ? (int)value.AsInt() : null;

    private static Guid? Id(IReadOnlyDictionary<string, WpValue>? trigger, string name) =>
        trigger is not null && trigger.TryGetValue(name, out var value) && value.Kind == WpValueKind.String && Guid.TryParse(value.AsString(), out var id) ? id : null;

    private static string KindOf(IReadOnlyDictionary<string, WpValue> trigger) => trigger.ContainsKey("user") ? "manual"
        : trigger.ContainsKey("caller") ? "called"
        : trigger.ContainsKey("request") ? "webhook"
        : trigger.ContainsKey("alarm") ? "alarm"
        : trigger.ContainsKey("commandId") ? "commandResult"
        : trigger.ContainsKey("event") ? trigger.ContainsKey("device") ? "event" : "scriptEvent"
        : trigger.ContainsKey("period") ? "maintenance"
        : trigger.ContainsKey("device") ? "property"
        : "schedule";

    private RunRow? Unfinished(AutomationRunId run) => _runs.GetValueOrDefault(run.Value) is { FinishedAt: null } row ? row : null;

    private RunRow Of(RunStart start) => _runs.GetValueOrDefault(start.Run.Value) ?? Add(start.Run.Value, start.Automation, start.Version, start.RequestedAt, start.Trigger, RunStage.Requested);

    private void Skipped(Guid id, StartSkippedBody body, DateTimeOffset at)
    {
        var row = _runs.GetValueOrDefault(id) ?? Add(id, body.Automation, body.Version, body.At, body.Trigger, RunStage.Requested);
        if (row is { StartedAt: null, FinishedAt: null })
        {
            // A start that somebody ended is cancelled; every other one did not run by the rules.
            (row.Status, row.FinishedAt) = (body.Reason == Contracts.AutomationErrors.RunCancelled ? RunStage.Cancelled : RunStage.Skipped, at);
            (row.Error, row.Count) = (body.Reason, body.Count);
        }
    }

    private void Finished(RunFinishedBody body, DateTimeOffset at)
    {
        if (Unfinished(body.Run) is not { } row)
        {
            return;
        }

        (row.Status, row.FinishedAt, row.Error, row.Step) = (Enum.Parse<RunStage>(body.Status.ToString()), at, body.Error, body.Step);
        (row.Message, row.MessageLeftOut) = body.Personal ? (null, true) : (body.Message, false);

        // The step it ended at says so too: a step that ends its run has no other record.
        foreach (var step in _steps.Values.Where(s => s.RunId == row.Id && s.CompletedAt is null))
        {
            (step.CompletedAt, step.Error) = (at, body.Error);
        }
    }

    private RunRow Add(Guid id, AutomationId automation, long? version, DateTimeOffset at, IReadOnlyDictionary<string, WpValue>? trigger, RunStage status)
    {
        var row = new RunRow
        {
            Id = id,
            AutomationId = automation.Value,
            Name = nameOf(automation),
            Version = version,
            Status = status,
            Kind = trigger is null ? null : KindOf(trigger),
            DeviceId = Id(trigger, "device"),
            AlarmId = Id(trigger, "alarm"),
            CommandId = Id(trigger, "commandId"),
            CallerRun = Id(trigger, "callerRun"),
            RequestedAt = at,
        };
        _runs[id] = row;
        NewRuns.Add(row);
        return row;
    }

    private RunStepRow Step(AutomationRunId run, int number, string step, DateTimeOffset at)
    {
        if (!_steps.TryGetValue((run.Value, number), out var row))
        {
            _steps[(run.Value, number)] = row = new RunStepRow { RunId = run.Value, Number = number, Step = step, StartedAt = at };
            NewSteps.Add(row);
        }

        return row;
    }
}
