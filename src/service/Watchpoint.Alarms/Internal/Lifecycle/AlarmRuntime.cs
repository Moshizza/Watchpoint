using System.Collections.Concurrent;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Alarms.Internal.Lifecycle;

/// <summary>The alarms of every partition, and the lifecycle sink of the alarm subscriber (spec ALM §7).</summary>
/// <param name="rules">The rules in force.</param>
/// <param name="codec">The record codec.</param>
/// <param name="registry">The record body registry (replay reads bodies).</param>
/// <param name="systemLog">Where the records of system alarms (no device) go: the global system stream; <see langword="null"/> drops them.</param>
/// <param name="notifications">The notification hook (escalations); <see langword="null"/> notifies nobody.</param>
/// <param name="procedures">The procedures (version on raise, answers, close checks); <see langword="null"/> without procedures.</param>
/// <param name="devices">The registry facts (alarms of deleted devices are closed); <see langword="null"/> treats every device as present.</param>
/// <param name="actions">The action runner (ALM §14); <see langword="null"/> runs no actions.</param>
/// <param name="time">The clock; the system's by default.</param>
/// <param name="audit">Hears of every record of a partition of this node that is in the log.</param>
internal sealed class AlarmRuntime(RuleSet rules, AlarmRecordCodec codec, ILogRecordTypeRegistry registry, ISystemAlarmLog? systemLog = null,
    IAlarmNotificationHook? notifications = null, Procedures.IProcedureCatalog? procedures = null, Rules.IDeviceFactsSource? devices = null,
    Actions.AlarmActionRunner? actions = null, TimeProvider? time = null, AlarmAudit? audit = null) : Actions.IAlarmActionRecorder, IDisposable
{
    /// <summary>Gets the record body registry.</summary>
    public ILogRecordTypeRegistry Registry => registry;

    /// <summary>How long closed alarms stay available to <c>Get</c>.</summary>
    public static readonly TimeSpan ClosedCache = TimeSpan.FromHours(24);

    private readonly ConcurrentDictionary<int, AlarmLifecycle> _partitions = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<int, AnsweredRaises> _answered = new();
    private readonly UnseenAlarms _unseen = new();
    private RaisedAlarms? _raised;

    /// <summary>
    /// Raised after every transition, with the alarm after it, on the partition worker; also for the transitions of partitions that run on other
    /// nodes (<see cref="Follow"/>). For what is shown only: nothing that acts may listen.
    /// </summary>
    public event Action<AlarmTransition>? Transitioned;

    /// <summary>
    /// Raised once when the partitions recovered together are complete. What a stored snapshot or a replay restores raises no
    /// <see cref="Transitioned"/>: whoever follows the alarms reads them again.
    /// </summary>
    public event Action? Recovered;

    /// <summary>
    /// Raised once on every node for each alarm: when its <c>alarm.raised</c> record is in the log, because before that the node may lose the
    /// partition and the next one raises the alarm itself, or after <see cref="RaisedAlarms.Patience"/> when the log is slow. Any thread.
    /// </summary>
    public event Action<Alarm>? Raised;

    /// <summary>Raised when a <c>Popup</c> action ran on another node: this node shows the popup to its own sessions. On the partition worker.</summary>
    public event Action<Actions.AlarmPopup>? PopupFollowed;

    /// <summary>Gets the lifecycle of a partition.</summary>
    /// <param name="partition">The partition.</param>
    /// <returns>The lifecycle.</returns>
    public AlarmLifecycle Partition(int partition) => _partitions.GetOrAdd(partition, p => new AlarmLifecycle(p, procedures));

    /// <summary>Loads what is stored of the alarms automations asked a partition for.</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="stored">The stored evaluation state; <see langword="null"/>: nothing is stored, and the whole log is read.</param>
    public void RestoreAnswered(int partition, EvaluationSnapshot? stored) =>
        Answered(partition).Load(stored?.Answered ?? [], stored is null ? DateTimeOffset.MinValue : stored.AnsweredSince, _time.GetUtcNow());

    /// <summary>Gets what automations asked a partition for before. It stays when the alarms are replaced by stored ones: all of it is in the log.</summary>
    /// <param name="partition">The partition.</param>
    /// <returns>What is remembered.</returns>
    public AnsweredRaises Answered(int partition) => _answered.GetOrAdd(partition, _ => new AnsweredRaises());

    /// <summary>Replaces the alarms of a partition by stored ones (recovery, before the replay).</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="alarms">The alarms.</param>
    public void Restore(int partition, IEnumerable<Alarm> alarms)
    {
        var lifecycle = new AlarmLifecycle(partition, procedures);
        foreach (var alarm in alarms)
        {
            lifecycle.Load(alarm);
        }

        lifecycle.TakeChanges();
        var before = Partition(partition);
        _unseen.Changing(partition, system: false, before);
        _unseen.Changing(partition, system: true, before);
        _partitions[partition] = lifecycle;
    }

    /// <summary>Gets the partitions that have alarms. Any thread, without a lock (<c>Values</c> would lock the dictionary).</summary>
    public IEnumerable<AlarmLifecycle> Partitions => _partitions.Select(p => p.Value);

    /// <summary>Finds an alarm in any partition. Any thread.</summary>
    /// <param name="id">The alarm.</param>
    /// <returns>The alarm, or <see langword="null"/>.</returns>
    public Alarm? Find(AlarmId id) => Partitions.Select(p => p.Find(id)).FirstOrDefault(a => a is not null);

    /// <summary>Gets what this node shows of the records of others.</summary>
    public ShownRecords Shown { get; } = new();

    /// <summary>Gets a rule in force.</summary>
    /// <param name="id">The rule.</param>
    /// <returns>The rule, or <see langword="null"/>.</returns>
    public AlarmRule? Rule(AlarmRuleId id) => rules.Index.Rules.FirstOrDefault(r => r.Rule.Id == id)?.Rule ?? Rules.AutomationRules.Find(id);

    /// <summary>
    /// Emits the records of transitions, tells the listeners and queues the actions they trigger (not during a recovery replay). Notifications are
    /// not queued: the record says them, and they are sent once it is in the log (ALM §14.1).
    /// </summary>
    /// <param name="context">The emitter.</param>
    /// <param name="transitions">The transitions.</param>
    /// <param name="key">Added to the index of each transition to make its record id (records of one alarm at one instant differ).</param>
    /// <param name="replayed">The transitions come from replayed records: no actions, even after the replay.</param>
    /// <param name="operation">The operation of a person that caused them: it makes the record ids, the same on every node.</param>
    /// <param name="repeated">Whether the operation is asked for again until the record is in the log: then a raised alarm is not stored before that.</param>
    public void Publish(IAlarmEmitter context, IReadOnlyList<AlarmTransition> transitions, int key = 0, bool replayed = false, Guid? operation = null, bool repeated = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        var asked = operation is not null && (repeated || transitions is [{ Kind: not "alarm.raised" }, ..]);
        for (var i = 0; i < transitions.Count; i++)
        {
            var envelope = codec.Envelope(transitions[i], key + i, operation,
                Actions.AlarmNotifications.Of(transitions[i], Rule(transitions[i].Alarm.RuleId), notifications));
            var lifecycle = Partition(context.Partition);
            lifecycle.Unlogged.Add(envelope, lifecycle.TakeBefore(transitions[i]), transitions[i].Alarm, asked);
            if (transitions[i].Alarm.Source.Device is null)
            {
                systemLog?.Append(context.Partition, envelope);
            }
            else
            {
                context.Emit(envelope);
            }

            Transitioned?.Invoke(transitions[i]);
            if (transitions[i].Kind == "alarm.raised")
            {
                _unseen.Announced(transitions[i].Alarm);
                RaisedOnce.Raised(transitions[i].Alarm);
            }

            // Not while the partition replays its log: the actions ran the first time (at most once, ALM §14).
            if (actions is not null && !context.IsRecovering && !replayed)
            {
                actions.Schedule(context, transitions[i], Rule(transitions[i].Alarm.RuleId), this);
            }
        }
    }

    /// <inheritdoc />
    public void RecordAction(IAlarmEmitter context, Alarm alarm, IReadOnlyDictionary<string, object?> detail, int key)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(alarm);
        var current = Partition(context.Partition).Find(alarm.Id) ?? alarm;
        Publish(context, [new AlarmTransition("alarm.actionExecuted", current, AlarmActor.System, context.Now, detail)], key);
    }

    /// <summary>Applies the requests of the evaluation engine.</summary>
    /// <param name="context">The emitter.</param>
    /// <param name="requests">The requests.</param>
    public void Handle(IAlarmEmitter context, IReadOnlyList<AlarmRequest> requests)
    {
        var lifecycle = Partition(context.Partition);

        // One batch: the record ids order the transitions of one instant (raised then resolved…) in the timeline.
        var transitions = new List<AlarmTransition>();
        foreach (var request in requests)
        {
            if (Rule(request.Rule) is not { } rule)
            {
                continue;
            }

            // System alarms (no device) live in the partition of their rule; another partition's evaluator must not raise them.
            if (request.Source is null && AlarmFunctions.SystemPartition(rule.Id) != context.Partition)
            {
                continue;
            }

            var device = request.Source;
            var source = new AlarmSource(device);
            switch (request)
            {
                case AlarmRequest.Raise raise:
                    var procedure = raise.Procedure ?? rule.Procedure;
                    var version = procedure is { } p ? procedures?.Current(p)?.Version : null;
                    transitions.AddRange(lifecycle.Raise(new RaiseSpec(rule, procedure, version, raise.TitleArgs), source, raise.Priority, raise.At, Guid.Empty,
                        NewId(rule.Id, device, raise.At)));
                    break;
                case AlarmRequest.Resolve resolve:
                    transitions.AddRange(lifecycle.Resolve(rule.Id, source, resolve.At));
                    break;
            }
        }

        Publish(context, transitions, replayed: requests.Any(r => r.Replay));
    }

    /// <summary>Time passed on a partition.</summary>
    /// <param name="context">The emitter.</param>
    public void Tick(IAlarmEmitter context)
    {
        var lifecycle = Partition(context.Partition);

        var transitions = new List<AlarmTransition>();

        // Not while the partition replays its log: the rules and the registry are today's, the log is the past's.
        if (!context.IsRecovering)
        {
            transitions.AddRange(lifecycle.Reconcile(context.Now, Rule, rules.IsDeleted, d => devices is not null && devices.Find(d) is null));
        }

        transitions.AddRange(lifecycle.ExpireShelving(context.Now));
        transitions.AddRange(lifecycle.Escalate(context.Now, Rule));
        Publish(context, transitions);
        lifecycle.PurgeClosed(context.Now - ClosedCache);
    }

    /// <summary>The recovery of one or more partitions is complete.</summary>
    public void OnRecovered() => Recovered?.Invoke();

    /// <summary>The alarms of devices of a partition are complete: at the start, or after a takeover. Those this node first sees now are announced.</summary>
    /// <param name="partition">The partition.</param>
    public void Complete(int partition) => Announce(_unseen.Complete(partition, Partition(partition).All));

    /// <summary>The same for the system alarms.</summary>
    /// <param name="partitions">The partitions this node gained.</param>
    public void CompleteSystem(IReadOnlyCollection<int> partitions) => Announce(_unseen.CompleteSystem(partitions, p => Partition(p).All));

    private void Announce(IReadOnlyList<Alarm> alarms)
    {
        foreach (var alarm in alarms)
        {
            RaisedOnce.Logged(alarm);
        }
    }

    /// <summary>Sets an alarm to the state a replayed record says it had.</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="record">The record.</param>
    public void Replay(int partition, LogRecord record)
    {
        var body = record.BodyAs<History.Contracts.AlarmTransitionBody>(registry);
        _unseen.Changing(partition, body.SourceId is null, Partition(partition));
        Partition(partition).Unlogged.TryTake(record.Envelope.Id, out _);
        Partition(partition).Replay(body, Rule(AlarmRuleId.From(body.RuleId)), record.Envelope.Kind, record.Envelope.Ts);
        Remember(partition, record.Envelope, Partition(partition).Find(AlarmId.From(body.Id))!);
        Audit(partition, record.Envelope, AlarmId.From(body.Id)); // the node that had the partition may have stopped before it did
        Shown.Applied(record.Envelope.Id);
    }

    /// <summary>
    /// Shows a transition another node wrote (spec ALM §9.1): the alarm gets the state of the record and the live lists hear of it. No action runs
    /// and nothing is recorded; that node did it.
    /// </summary>
    /// <param name="partition">The partition.</param>
    /// <param name="record">The record.</param>
    public void Follow(int partition, LogRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var body = record.BodyAs<History.Contracts.AlarmTransitionBody>(registry);
        var rule = Rule(AlarmRuleId.From(body.RuleId));
        var lifecycle = Partition(partition);
        var id = AlarmId.From(body.Id);
        var ours = lifecycle.Unlogged.TryTake(record.Envelope.Id, out _);
        if (!ours && lifecycle.Unlogged.TryDrop(id, out var logged))
        {
            lifecycle.Reset(id, logged);
            RaisedOnce.TakenBack(id);
        }

        lifecycle.Replay(body, rule, record.Envelope.Kind, record.Envelope.Ts);
        var alarm = lifecycle.Find(id)!;
        Remember(partition, record.Envelope, alarm);
        Transitioned?.Invoke(new AlarmTransition(record.Envelope.Kind, alarm, AlarmActor.System, record.Envelope.Ts));
        if (record.Envelope.Kind == "alarm.raised")
        {
            _unseen.Announced(alarm);
            RaisedOnce.Logged(alarm);
        }

        // Written here just before the partition went: the popup was shown.
        if (!ours && record.Envelope.Kind == "alarm.actionExecuted" && rule is not null && Actions.AlarmActionRunner.PopupOf(body.Detail, rule) is { } popup)
        {
            PopupFollowed?.Invoke(new Actions.AlarmPopup(alarm, popup.Audience, popup.On));
        }

        Shown.Applied(record.Envelope.Id);
    }

    /// <summary>A record this node made is in the log.</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="record">The record.</param>
    public void Written(int partition, LogEnvelope record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (Partition(partition).Unlogged.TryTake(record.Id, out var alarm))
        {
            Remember(partition, record, alarm);
            Audit(partition, record, alarm.Id);
            if (record.Kind == "alarm.raised")
            {
                RaisedOnce.Logged(alarm);
            }
        }
    }

    /// <summary>A record of an alarm that no rule of the site raised is in the log.</summary>
    private void Remember(int partition, LogEnvelope record, Alarm alarm)
    {
        if (Rules.AutomationRules.Find(alarm.RuleId) is not null && record.Kind is "alarm.closed" or "alarm.occurred")
        {
            Answered(partition).Add(new AnsweredRaise(alarm.Id.Value, record.Ts, record.Kind == "alarm.occurred" ? record.Id : null));
        }
    }

    private void Audit(int partition, LogEnvelope record, AlarmId alarm) => audit?.Logged(record, Partition(partition).Find(alarm)?.Policy.ReportRequired == true);

    /// <summary>
    /// The records of a partition that are not in the log never will be, because another node runs it or the log refused them: its alarms are set to what the log says.
    /// </summary>
    /// <param name="partition">The partition.</param>
    /// <param name="record">Only the alarm of this record.</param>
    public void TakeBack(int partition, Guid? record = null)
    {
        var lifecycle = Partition(partition);
        IEnumerable<AlarmId> alarms = record is { } r ? (lifecycle.Unlogged.AlarmOf(r) is { } one ? [one] : []) : lifecycle.Unlogged.Alarms();
        var changed = false;
        foreach (var id in alarms)
        {
            if (lifecycle.Unlogged.TryDrop(id, out var logged))
            {
                lifecycle.Reset(id, logged);
                RaisedOnce.TakenBack(id);
                changed = true;
            }
        }

        if (changed)
        {
            OnRecovered();
        }
    }

    /// <summary>
    /// The log refused one record of a system alarm for good, and takes the ones after it. What a person asked for is taken back; what the alarm did itself
    /// stays as it is shown, the raising most of all, as with the alarms of devices.
    /// </summary>
    /// <param name="partition">The partition.</param>
    /// <param name="record">The record.</param>
    public void Refused(int partition, Guid record)
    {
        var lifecycle = Partition(partition);
        if (lifecycle.Unlogged.AlarmOf(record) is { } id && lifecycle.Unlogged.TryRefuse(record, out var before))
        {
            lifecycle.Reset(id, before);
            OnRecovered();
        }
    }

    /// <inheritdoc />
    public void Dispose() => _raised?.Dispose();

    private RaisedAlarms RaisedOnce => LazyInitializer.EnsureInitialized(ref _raised, () => new RaisedAlarms(alarm => Raised?.Invoke(alarm), _time));

    private static AlarmId NewId(AlarmRuleId rule, DeviceId? device, DateTimeOffset at)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{rule.Value:N}|{(device?.Value ?? Guid.Empty):N}|{at.UtcTicks}"));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x70);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return AlarmId.From(new Guid(bytes));
    }
}
