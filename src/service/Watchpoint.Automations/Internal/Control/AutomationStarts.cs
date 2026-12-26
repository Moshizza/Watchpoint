using System.Text.Json;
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
internal sealed class AutomationStarts(AutomationCatalog catalog, RunStore runs, RunJournal journal, IdentityCheck identities) : IAutomationStarts
{
    /// <inheritdoc />
    public Result Check(AutomationId automation, JsonElement? parameters, bool byHand, IDraftView? draft = null) => Values(automation, parameters, byHand, draft, out _);

    /// <inheritdoc />
    public bool May(UserId user, AutomationId automation, IDraftView? draft = null) => Find(automation, draft) is { } found && identities.MayStart(user, found);

    /// <inheritdoc />
    public bool NeedsProof(AutomationId automation, IDraftView? draft = null) =>
        Find(automation, draft) is { } found && AutomationCalls.WithCalled(found, id => Find(id, draft)).Any(a => identities.Check(a, null).StepUp);

    /// <inheritdoc />
    public async Task<Result> StartAsync(AutomationStart start, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(start);
        if (Values(start.Automation, start.Parameters, byHand: false, null, out var values) is { IsSuccess: false } refused)
        {
            return refused;
        }

        if (!May(start.Identity, start.Automation))
        {
            return Error.Forbidden(AutomationErrors.IdentityMissingRights, ("permission", AutomationPermissions.Run));
        }

        values["time"] = WpValue.Timestamp(start.At.ToUniversalTime());
        values["caller"] = WpValue.String(start.Caller);
        values["alarm"] = WpValue.String(start.Alarm.Value.ToString("D"));
        if (start.Cause is { } cause)
        {
            values["callerRun"] = WpValue.String(cause.Value.ToString("D"));
        }

        var run = AutomationRecords.RunOf(start.Automation, start.Reason, start.At);
        await journal.CatchUpAsync(ct).ConfigureAwait(false);
        if (!runs.Knows(run))
        {
            await journal.AskAsync(run, new StartRequestedBody(start.Automation, catalog.All[start.Automation].Version, start.At, values, start.Cause), ct).ConfigureAwait(false);
        }

        return Result.Success();
    }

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
