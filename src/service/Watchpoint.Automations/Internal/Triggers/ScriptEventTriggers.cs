using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Compile;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Events.Contracts;
using Watchpoint.Expressions.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Automations.Internal.Triggers;

/// <summary>
/// Starts automations when a script emits an event (spec AUT §6, SCR §7), on the node that runs the automations. The id of the run comes from the automation and the
/// record, so what is read again after a change of the node starts nothing twice.
/// </summary>
/// <param name="catalog">The automations in force.</param>
/// <param name="runs">The runs.</param>
/// <param name="journal">Their log.</param>
/// <param name="reader">Finds where to begin.</param>
/// <param name="consumers">Follows the events.</param>
/// <param name="records">The record kinds.</param>
/// <param name="identity">Which log it is.</param>
/// <param name="identities">Who may see personal data.</param>
/// <param name="calendars">The calendars.</param>
/// <param name="zone">The time zone of the site.</param>
/// <param name="time">The clock.</param>
/// <param name="logger">The logger.</param>
internal sealed class ScriptEventTriggers(AutomationCatalog catalog, RunStore runs, RunJournal journal, IEventLogReader reader, ILogConsumerFactory consumers, ILogRecordTypeRegistry records,
    IEventLogIdentity identity, IdentityCheck identities, IActiveCalendars calendars, SiteZone zone, TimeProvider time, ILogger<ScriptEventTriggers> logger)
{
    /// <summary>How old an event may be that a node still looks at when it begins: as old as the oldest start that may run, and shorter than runs are remembered.</summary>
    public static readonly TimeSpan LooksBack = AutomationReader.LongestStartAge;

    private static readonly TimeSpan _poll = TimeSpan.FromMilliseconds(100);
    private static readonly string[] _kinds = [HistoryRecordKinds.SysEvent];

    /// <summary>Looks at the events of a short while ago, then at every new one, until cancelled.</summary>
    /// <param name="ct">Cancelled when this node does not run the automations any more.</param>
    /// <returns>A task.</returns>
    public async Task RunAsync(CancellationToken ct)
    {
        var end = await reader.GetRecoverySequenceAsync(LogStream.Sys, ct).ConfigureAwait(false);
        var from = await reader.FindSequenceAsync(LogStream.Sys, null, time.GetUtcNow() - LooksBack, end, ct).ConfigureAwait(false) ?? end + 1;

        // What an engine before this one asked for is known from here on.
        await journal.CatchUpAsync(ct).ConfigureAwait(false);
        await foreach (var batch in consumers.FollowAsync(LogStream.Sys, _kinds, from, 200, _poll, ct).ConfigureAwait(false))
        {
            foreach (var record in batch.Records.Where(records.CanRead))
            {
                await LookAsync(record, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task LookAsync(LogRecord record, CancellationToken ct)
    {
        var e = record.Envelope;
        var triggers = catalog.Triggers;
        if (!triggers.HasScriptEvents || e.Ts < time.GetUtcNow() - LooksBack || e.Ts < identity.ReplacedAt(LogStream.Sys))
        {
            return;
        }

        var body = record.BodyAs<SysEventBody>(records);
        if (!body.Kind.StartsWith(IScriptEventCatalogue.Prefix, StringComparison.Ordinal))
        {
            return;
        }

        foreach (var live in triggers.ScriptEvent(body.Kind))
        {
            var run = AutomationRecords.RunOf(live.Id, e);
            if (e.Ts >= live.PublishedAt && !runs.Knows(run) && Match(live, e, body) is { } values)
            {
                await journal.AskAsync(run, new StartRequestedBody(live.Id, live.Version, e.Ts, values, e.Corr.AutomationRun), ct, e.Corr.Script).ConfigureAwait(false);
            }
        }
    }

    private Dictionary<string, WpValue>? Match(LiveAutomation live, LogEnvelope e, SysEventBody body)
    {
        var compiled = live.Compiled!;
        var hidden = body.PersonalFields is { Count: > 0 } people && !identities.MaySeePersonalData(compiled.Automation.Identity) ? people : [];
        Dictionary<string, WpValue> values = new(StringComparer.Ordinal)
        {
            ["time"] = WpValue.Timestamp(e.Ts.ToUniversalTime()),
            ["event"] = WpValue.String(body.Kind),
            ["severity"] = WpValue.String(JsonNamingPolicy.CamelCase.ConvertName((body.Severity ?? Severity.Normal).ToString())),
        };
        foreach (var (name, value) in body.Payload.Where(p => !hidden.Contains(p.Key)))
        {
            values["payload." + name] = value;
        }

        try
        {
            return !compiled.Expressions.TryGetValue(AutomationSubscriber.ConditionPath, out var condition) || condition.Evaluate(new FlowContext(e.Ts, zone.Now,
                new Dictionary<string, IExprObject>(StringComparer.Ordinal) { ["trigger"] = new ValueBag(values) }, calendars.IsActive)).AsCondition() ? values : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // One automation that cannot be evaluated does not keep the others from starting.
            AutomationsLog.TriggerFailed(logger, compiled.Automation.Key, e.Id, ex);
            return null;
        }
    }
}
