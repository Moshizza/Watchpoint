using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Commands.Contracts;
using Watchpoint.Expressions.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Automations.Internal.Triggers;

/// <summary>
/// Turns records into start requests (spec AUT §6), in the partition of the device: a match writes <c>automation.startRequested</c> after the record that
/// caused it. Nothing is remembered between records, so a replay after a stop finds the same matches and asks for the same runs; the log keeps each once.
/// </summary>
/// <param name="catalog">The automations in force.</param>
/// <param name="registry">The devices.</param>
/// <param name="types">Their types.</param>
/// <param name="states">Their states; the state module has applied the record already.</param>
/// <param name="commands">The commands, for what a result belongs to; asked for at the first use, because they need the partitions, and those their subscribers.</param>
/// <param name="rights">What the identity may see.</param>
/// <param name="calendars">The calendars.</param>
/// <param name="zone">The time zone of the site.</param>
/// <param name="records">The record kinds.</param>
/// <param name="positions">How far each partition is.</param>
/// <param name="logger">The logger.</param>
internal sealed class AutomationSubscriber(AutomationCatalog catalog, IRegistryReader registry, ITypeCatalog types, IStateReader states, Func<ICommandService> commands,
    IRightsEvaluator rights, IActiveCalendars calendars, SiteZone zone, ILogRecordTypeRegistry records, TriggerPositions positions, ILogger<AutomationSubscriber> logger)
    : IPartitionSubscriber
{
    /// <summary>Where the condition of a trigger stands.</summary>
    public const string ConditionPath = "/trigger/condition";

    private static readonly PermissionCode _personalData = PermissionCode.FromTrusted("operate.personalData.view");

    private static readonly Dictionary<string, AlarmChange> _alarmKinds = Enum.GetValues<AlarmChange>()
        .ToDictionary(c => "alarm." + JsonNamingPolicy.CamelCase.ConvertName(c.ToString()), c => c, StringComparer.Ordinal);

    private static readonly Dictionary<string, CommandState> _commandKinds = new[]
    {
        CommandState.Rejected, CommandState.Succeeded, CommandState.Failed, CommandState.TimedOut, CommandState.Expired, CommandState.Cancelled, CommandState.Verified,
        CommandState.Unverified,
    }.ToDictionary(s => "command." + JsonNamingPolicy.CamelCase.ConvertName(s.ToString()), s => s, StringComparer.Ordinal);

    private readonly ScopeMatcher _scopes = new(registry);

    /// <inheritdoc />
    public int Order => 400;

    /// <inheritdoc />
    public string Name => "automations";

    /// <inheritdoc />
    public long? GetRecoveryCheckpoint(int partition) => positions.Of(partition);

    /// <inheritdoc />
    public void OnRecords(PartitionContext context, IReadOnlyList<LogRecord> records)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(records);
        for (var i = 0; i < records.Count; i++)
        {
            foreach (var request in Requests(records, i))
            {
                context.Emit(request);
            }

            positions.Advance(context.Partition, records[i].Sequence);
        }
    }

    /// <summary>The start requests a record leads to.</summary>
    /// <param name="batch">The records handed out together: the states are those after the last one.</param>
    /// <param name="index">The record.</param>
    /// <returns>The requests, one per automation at most.</returns>
    public IEnumerable<LogEnvelope> Requests(IReadOnlyList<LogRecord> batch, int index)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var record = batch[index];
        var e = record.Envelope;
        if (e.Dev is not { } device || Read(record) is not { } input || input.Automations.Count == 0
            || !registry.GetDevice(device).TryGetValue(out var target, out _) || !types.Get(target.Type).TryGetValue(out var type, out _))
        {
            yield break;
        }

        var then = new Lazy<Dictionary<PropertyPath, WpValue>>(() => ValuesAt(batch, index, device));
        foreach (var live in input.Automations)
        {
            if (e.Ts < live.PublishedAt)
            {
                // Looked at again after a stop: it happened before anybody published this version.
                continue;
            }

            Dictionary<string, WpValue>? values;
            try
            {
                values = Match(live, input, e, target, type, then);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // One automation that cannot be evaluated does not keep the others from starting.
                AutomationsLog.TriggerFailed(logger, live.Compiled!.Automation.Key, e.Id, ex);
                continue;
            }

            if (values is not null)
            {
                var run = AutomationRecords.RunOf(live.Id, e);
                yield return new LogEnvelope(run.Value, AutomationRecords.StartRequested, e.Ts, null, e.P, device, null, new RecordOrigin(RecordOriginType.Automation, live.Id.Value),
                    new RecordCorrelation(AutomationRun: run), Body(new StartRequestedBody(live.Id, live.Version, e.Ts, values, e.Corr.AutomationRun)));
            }
        }
    }

    /// <summary>
    /// The properties of a device that were different right after a record than they are now: a batch is applied to the states as a whole before anybody
    /// looks at its records. The first later change of a property says what it was until then.
    /// </summary>
    private Dictionary<PropertyPath, WpValue> ValuesAt(IReadOnlyList<LogRecord> batch, int index, DeviceId device)
    {
        Dictionary<PropertyPath, WpValue> values = [];
        for (var i = index + 1; i < batch.Count; i++)
        {
            if (batch[i].Envelope is { Kind: RecordKinds.Property } e && e.Dev == device && batch[i].BodyAs<PropertyRecordBody>(records) is var later
                && PropertyPath.Parse(later.Path).TryGetValue(out var path, out _))
            {
                values.TryAdd(path, later.Prev ?? WpValue.Null);
            }
        }

        // The record's own value, whatever the states say: they may not have it in a replay.
        if (batch[index].Envelope.Kind == RecordKinds.Property && batch[index].BodyAs<PropertyRecordBody>(records) is var own
            && PropertyPath.Parse(own.Path).TryGetValue(out var changed, out _))
        {
            values[changed] = own.Value;
        }

        return values;
    }

    private JsonElement Body(StartRequestedBody body) => records.SerializeBody(AutomationRecords.StartRequested, body);

    /// <summary>What a record says and whom it can start.</summary>
    private Input? Read(LogRecord record)
    {
        var e = record.Envelope;
        var index = catalog.Triggers;
        switch (e.Kind)
        {
            case RecordKinds.Event when record.BodyAs<EventRecordBody>(records) is { Replayed: false } body && EventPath.Parse(body.Path).TryGetValue(out var kind, out _):
                return new Input(index.Event(kind), Event: body, Kind: kind);
            case RecordKinds.Property when record.BodyAs<PropertyRecordBody>(records) is { } body && PropertyPath.Parse(body.Path).TryGetValue(out var path, out _):
                return new Input(index.Property(path), Property: body, Path: path);
            case var kind when _alarmKinds.TryGetValue(kind, out var change):
                return index.Alarm(change) is { Count: > 0 } alarms ? new Input(alarms, Alarm: record.BodyAs<AlarmTransitionBody>(records), Change: change) : null;
            case var kind when _commandKinds.TryGetValue(kind, out var outcome):
                return index.Command(outcome) is { Count: > 0 } results && e.Corr.Command is { } id && commands().Get(id).TryGetValue(out var command, out _)
                    ? new Input(results, Command: command, Outcome: outcome)
                    : null;
            default:
                return null;
        }
    }

    /// <summary>The values of <c>trigger</c> when the record matches; else <see langword="null"/>.</summary>
    private Dictionary<string, WpValue>? Match(LiveAutomation live, Input input, LogEnvelope e, Device device, DeviceTypeDefinition type,
        Lazy<Dictionary<PropertyPath, WpValue>> then)
    {
        var automation = live.Compiled!.Automation;
        if (Compile.FlowCompiler.ScopeOf(automation.Trigger) is { } scope && !_scopes.Contains(scope, device.Id))
        {
            return null;
        }

        var values = new Dictionary<string, WpValue>(StringComparer.Ordinal)
        {
            ["time"] = WpValue.Timestamp(e.Ts.ToUniversalTime()),
            ["device"] = WpValue.String(device.Id.Value.ToString("D")),
            ["deviceName"] = WpValue.String(DeviceObject.NameOf(device)),
            ["type"] = WpValue.String(device.Type.Id.Value),
            ["location"] = WpValue.String(device.LocationId.Value.ToString("D")),
        };
        switch (automation.Trigger)
        {
            case Trigger.Event:
                values["event"] = WpValue.String(input.Kind.Value);
                values["severity"] = Word(input.Event!.Severity);
                AddPayload(values, input, automation, device, type, e.Ts);
                break;
            case Trigger.Alarm t:
                var alarm = input.Alarm!;
                if (alarm.Priority < t.MinPriority || alarm.Priority > t.MaxPriority || (t.Rules.Count > 0 && !t.Rules.Contains(AlarmRuleId.From(alarm.RuleId))))
                {
                    return null;
                }

                values["alarm"] = WpValue.String(alarm.Id.ToString("D"));
                values["transition"] = Word(input.Change);
                values["rule"] = WpValue.String(alarm.RuleId.ToString("D"));
                values["ruleKey"] = WpValue.String(alarm.RuleKey);
                values["priority"] = WpValue.Int(alarm.Priority);
                break;
            case Trigger.CommandResult t:
                if (!t.Commands.Contains(input.Command!.Path))
                {
                    return null;
                }

                values["command"] = WpValue.String(input.Command.Path.Value);
                values["commandId"] = WpValue.String(input.Command.Id.Value.ToString("D"));
                values["outcome"] = Word(input.Outcome);
                break;
        }

        if (live.Compiled.Expressions.GetValueOrDefault(ConditionPath) is not { } condition)
        {
            return values;
        }

        if (input.Property is not { } change)
        {
            return Holds(condition, values, e.Ts, device, type, then.Value) ? values : null;
        }

        // The condition became true with this value: it holds now and did not hold with the value before. A first value is no change.
        return change.Prev is { Kind: not WpValueKind.Null } before
            && Holds(condition, values, e.Ts, device, type, then.Value)
            && !Holds(condition, values, e.Ts, device, type, new Dictionary<PropertyPath, WpValue>(then.Value) { [input.Path] = before })
            ? values : null;
    }

    private bool Holds(CompiledExpression condition, Dictionary<string, WpValue> values, DateTimeOffset at, Device device, DeviceTypeDefinition type,
        IReadOnlyDictionary<PropertyPath, WpValue> then)
    {
        var objects = new Dictionary<string, IExprObject>(StringComparer.Ordinal) { ["trigger"] = new ValueBag(values) };
        if (states.Get(device.Id.Value).TryGetValue(out var state, out _))
        {
            objects["device"] = new DeviceObject(state, device, type, registry, at, then);
        }

        return condition.Evaluate(new FlowContext(at, zone.Now, objects, calendars.IsActive)).AsCondition();
    }

    /// <summary>The fields of an event. Personal ones only for an identity that may see them: a flow could pass them on.</summary>
    private void AddPayload(Dictionary<string, WpValue> values, Input input, Automation automation, Device device, DeviceTypeDefinition type, DateTimeOffset at)
    {
        var personal = type.Events.GetValueOrDefault(input.Kind)?.PersonalDataFields ?? [];
        var visible = personal.Count == 0 || rights.Authorize(automation.Identity, _personalData, new AuthorizationTarget.Device(device.Id), at).Allowed;
        foreach (var (name, value) in input.Event!.Payload)
        {
            if (visible || !personal.Contains(name))
            {
                values["payload." + name] = value;
            }
        }
    }

    private static WpValue Word<T>(T value)
        where T : struct, Enum => WpValue.String(JsonNamingPolicy.CamelCase.ConvertName(value.ToString()));

    private sealed record Input(IReadOnlyList<LiveAutomation> Automations, EventRecordBody? Event = null, EventPath Kind = default, PropertyRecordBody? Property = null,
        PropertyPath Path = default, AlarmTransitionBody? Alarm = null, AlarmChange Change = default, Command? Command = null, CommandState Outcome = default);
}

/// <summary>
/// How far the triggers of each partition are, stored with the snapshots (STA §8): after a stop the records behind it are looked at again, so that a match
/// whose request was not written yet is not lost.
/// </summary>
internal sealed class TriggerPositions : ISnapshotParticipant
{
    private readonly long[] _applied = new long[Partitioning.PartitionCount];

    /// <inheritdoc />
    public string Consumer => "automations";

    /// <inheritdoc />
    public string Kind => "automation-trigger";

    /// <summary>The last record looked at.</summary>
    /// <param name="partition">The partition.</param>
    /// <returns>Its sequence; 0: none.</returns>
    public long Of(int partition) => Volatile.Read(ref _applied[partition]);

    /// <summary>A record was looked at.</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="sequence">The record.</param>
    public void Advance(int partition, long sequence)
    {
        if (sequence > Of(partition))
        {
            Volatile.Write(ref _applied[partition], sequence);
        }
    }

    /// <inheritdoc />
    public SnapshotContribution Collect(int partition) => new([], []);

    /// <inheritdoc />
    public void Restore(int partition, IReadOnlyList<StateItem> items)
    {
    }

    /// <inheritdoc />
    public void RestoreCheckpoint(int partition, long checkpoint) => Volatile.Write(ref _applied[partition], checkpoint);

    /// <inheritdoc />
    public SnapshotPosition Position(int partition) => new(Of(partition));
}
