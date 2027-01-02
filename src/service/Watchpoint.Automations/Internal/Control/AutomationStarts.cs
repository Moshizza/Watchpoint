using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Compile;
using Watchpoint.Automations.Internal.Configuration;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Automations.Internal.Triggers;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Automations.Internal.Control;

/// <summary>Starts for other modules, on any node (spec AUT §7.8).</summary>
/// <param name="catalog">The automations.</param>
/// <param name="runs">The runs.</param>
/// <param name="journal">Their log.</param>
/// <param name="identities">Who may start what.</param>
/// <param name="time">The clock.</param>
/// <param name="logger">The logger.</param>
/// <param name="audit">The audit trail.</param>
internal sealed class AutomationStarts(AutomationCatalog catalog, RunStore runs, RunJournal journal, IdentityCheck identities, TimeProvider time, ILogger<AutomationStarts> logger,
    IAuditSink? audit = null) : IAutomationStarts, IAsyncDisposable
{
    private readonly AuditOutbox _audit = new(audit, time, ex => AutomationsLog.AuditFailed(logger, ex), (action, lost) => AutomationsLog.AuditLost(logger, action, lost));

    /// <inheritdoc />
    public Result Check(AutomationId automation, JsonElement? parameters, bool byHand, IDraftView? draft = null) => Values(automation, parameters, byHand, draft, out _);

    /// <inheritdoc />
    public bool May(UserId user, AutomationId automation, IDraftView? draft = null) => Find(automation, draft) is { } found && identities.MayStart(user, found);

    /// <inheritdoc />
    public bool NeedsProof(AutomationId automation, IDraftView? draft = null) =>
        Find(automation, draft) is { } found && AutomationCalls.WithCalled(found, id => Find(id, draft)).Any(a => identities.Check(a, null).StepUp);

    /// <inheritdoc />
    public AutomationId? Find(UserId user, string keyOrId) =>
        (Guid.TryParse(keyOrId, out var id) ? catalog.All.GetValueOrDefault(AutomationId.From(id)) : catalog.All.Values.FirstOrDefault(a => a.Automation?.Key == keyOrId)) is { Automation: { } automation } live
            && identities.Knows(user, automation) ? live.Id : null;

    /// <inheritdoc />
    public async Task<Result<AutomationRunId>> StartAsync(AutomationStart start, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(start);
        if (Values(start.Automation, start.Parameters, byHand: false, null, out var values) is { IsSuccess: false } refused)
        {
            return refused.Error;
        }

        if (!May(start.Identity, start.Automation))
        {
            return Error.Forbidden(AutomationErrors.IdentityMissingRights, ("permission", AutomationPermissions.Run));
        }

        values["time"] = WpValue.Timestamp(start.At.ToUniversalTime());
        values["caller"] = WpValue.String(start.Caller);
        if (start.Alarm is { } alarm)
        {
            values["alarm"] = WpValue.String(alarm.Value.ToString("D"));
        }

        if (start.Cause is { } cause)
        {
            values["callerRun"] = WpValue.String(cause.Value.ToString("D"));
        }

        var run = AutomationRecords.RunOf(start.Automation, start.Reason, start.At);
        await journal.CatchUpAsync(ct).ConfigureAwait(false);
        if (!runs.Knows(run))
        {
            await journal.AskAsync(run, new StartRequestedBody(start.Automation, catalog.All[start.Automation].Version, start.At, values, start.Cause), ct, start.Script).ConfigureAwait(false);
        }

        if (start is { Script: { } script, Alarm: null } && _audit.IsActive)
        {
            // The id is that of the run: asked for again, it is stored once.
            Dictionary<string, object> detail = new(StringComparer.Ordinal) { ["run"] = run.Value, ["runsAs"] = start.Identity.Value };
            if (script.Run is { } by)
            {
                detail["scriptRun"] = by.Value;
            }

            _audit.Add(new AuditRecord(new AuditAction("automations.started"), AuditOutcome.Success,
                new AuditActor(ActorKind.Script, script.Id.Value, script.Id.Value.ToString("D"), null, null, null, null), [new AuditObjectRef("automations.automation", start.Automation.Value)],
                null, JsonSerializer.SerializeToElement(detail), AuditSeverity.Normal, run.Value, start.At, run.Value));
        }

        return run;
    }

    /// <inheritdoc />
    public async Task<AutomationOutcome?> WaitAsync(AutomationRunId run, bool untilEnded, CancellationToken ct)
    {
        var changed = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        void Wake(AutomationRunId which)
        {
            if (which == run)
            {
                changed.Writer.TryWrite(true);
            }
        }

        runs.Changed += Wake;
        try
        {
            while (true)
            {
                var place = runs.PlaceOf(run);
                if (place.Ended is { } ended)
                {
                    return new AutomationOutcome(ended.Ran, ended.Error);
                }

                if (place.IsNowhere)
                {
                    return null;
                }

                if (!untilEnded && place.Asked is null)
                {
                    return new AutomationOutcome(true, null);
                }

                await changed.Reader.ReadAsync(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            runs.Changed -= Wake;
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _audit.DisposeAsync();

    private Automation? Find(AutomationId id, IDraftView? draft) => draft?.Entries.FirstOrDefault(e => e.Ref.Type == AutomationDocuments.Type && e.Ref.Id == id.Value) is not { } entry
        ? catalog.All.GetValueOrDefault(id)?.Automation
        : entry.Operation != EntryOperation.Delete && entry.Content is { } content ? AutomationReader.Read(id.Value, content).Automation : null;

    private Result Values(AutomationId id, JsonElement? parameters, bool byHand, IDraftView? draft, out Dictionary<string, WpValue> values)
    {
        values = [];
        if (Find(id, draft) is not { } automation)
        {
            return Result.Failure(catalog.All.ContainsKey(id) ? Error.Conflict(AutomationErrors.StartCannotRun) : Error.NotFound(AutomationErrors.AutomationNotFound, ("id", id.Value)));
        }

        if (byHand ? automation.Trigger is not Trigger.Manual : automation.Trigger is not Trigger.Called)
        {
            return Result.Failure(byHand ? Error.Conflict(AutomationErrors.StartNotManual) : Error.Conflict(AutomationErrors.CallNotCalled, ("automation", automation.Name.Default)));
        }

        List<FieldError> errors = [];
        values = GivenValues.Read(automation.Trigger.Given, parameters, errors);
        return errors.Count > 0 ? Result.Failure(CommonErrors.ValidationFailed(errors)) : Result.Success();
    }
}
