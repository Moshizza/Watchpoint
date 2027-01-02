using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Time;

namespace Watchpoint.Alarms.Internal.Engine;

/// <summary>
/// The evaluation engine of the alarm rules (spec ALM §5): turns inputs into raise and resolve requests. It keeps the evaluation state of
/// the rules (delays, count windows, sequences, open event alarms) and nothing else: the same inputs in the same order give the same
/// requests (replay), and it never reads the wall clock.
/// </summary>
internal sealed class RuleEvaluator
{
    private readonly Func<RuleIndex> _index;
    private readonly ScopeResolver _scope;
    private readonly OverrideResolver _overrides;
    private readonly IDeviceFactsSource _facts;
    private readonly IAlarmDeviceSource _devices;
    private readonly ICalendarProbe _calendars;
    private readonly Func<SiteTimeZone> _zone;
    private readonly int _tickBudget;
    private readonly Action<AlarmRuleId, string>? _onError;
    private readonly Action<AlarmRuleId, int>? _onEvicted;
    private readonly int _maxKeysPerRule;

    private readonly Dictionary<Key, StateEntry> _states = [];
    private readonly RuleKeyed<List<DateTimeOffset>> _counts = new();
    private readonly RuleKeyed<SequenceProgress> _sequences = new();
    private readonly HashSet<Key> _open = [];
    private readonly Dictionary<Key, PendingRaise> _pending = [];
    private readonly HashSet<Key> _watch = [];
    private readonly HashSet<Key> _due = [];
    private readonly HashSet<AlarmRuleId> _looked = [];
    private readonly Dictionary<AlarmRuleId, Queue<DeviceId>> _looking = [];
    private long? _registryRevision;
    private int _tickCursor;

    /// <summary>The most keys (devices, or the rule itself) a composite rule tracks in its count windows or sequences (ALM §10).</summary>
    public const int DefaultMaxKeysPerRule = 10_000;

    /// <summary>Initializes a new instance of the <see cref="RuleEvaluator"/> class.</summary>
    /// <param name="index">The current rule index (swapped atomically by the owner).</param>
    /// <param name="scope">The scope resolver.</param>
    /// <param name="overrides">The override resolver.</param>
    /// <param name="facts">The registry.</param>
    /// <param name="devices">The device state for expressions.</param>
    /// <param name="calendars">The calendars.</param>
    /// <param name="zone">The site time zone, read at each evaluation: it can change.</param>
    /// <param name="tickBudget">The most (rule, device) pairs a tick evaluates (<c>Alarms:TickBudget</c>).</param>
    /// <param name="onError">Called for each evaluation that failed at run time (counted as false).</param>
    /// <param name="onEvicted">Called when a composite rule's windows reached their bound and the oldest keys were dropped (log 2620).</param>
    /// <param name="maxKeysPerRule">The bound of the keys a composite rule tracks.</param>
    public RuleEvaluator(Func<RuleIndex> index, ScopeResolver scope, OverrideResolver overrides, IDeviceFactsSource facts, IAlarmDeviceSource devices,
        ICalendarProbe calendars, Func<SiteTimeZone> zone, int tickBudget = 5000, Action<AlarmRuleId, string>? onError = null, Action<AlarmRuleId, int>? onEvicted = null,
        int maxKeysPerRule = DefaultMaxKeysPerRule)
    {
        _onEvicted = onEvicted;
        _maxKeysPerRule = maxKeysPerRule;
        _index = index;
        _scope = scope;
        _overrides = overrides;
        _facts = facts;
        _devices = devices;
        _calendars = calendars;
        _zone = zone;
        _tickBudget = tickBudget;
        _onError = onError;
    }

    /// <summary>Exports the evaluation state (delays, count windows, sequences, open event alarms) for the snapshot (ALM §9).</summary>
    /// <returns>The state.</returns>
    public EvaluationSnapshot Export() => new(
        [.. _states.Select(p => new StateSnapshot(p.Key.Rule.Value, p.Key.Device?.Value, (int)p.Value.Phase, p.Value.Since, p.Value.Cause))],
        [.. _counts.Select(p => new CountSnapshot(p.Key.Rule.Value, p.Key.Device?.Value, [.. p.Value]))],
        [.. _sequences.Select(p => new SequenceSnapshot(p.Key.Rule.Value, p.Key.Device?.Value, p.Value.Position, p.Value.StartedAt, p.Value.Source?.Value))],
        [.. _open.Select(k => new KeySnapshot(k.Rule.Value, k.Device?.Value))],
        [.. _pending.Select(p => new PendingSnapshot(p.Key.Rule.Value, p.Key.Device?.Value, p.Value.Since, p.Value.Priority, p.Value.Cause, p.Value.Immediate, p.Value.TitleArgs))],
        [.. _watch.Select(k => new KeySnapshot(k.Rule.Value, k.Device?.Value))],
        SystemSequence,
        SystemStream,
        Looked: [.. _looked.Select(r => r.Value)]);

    /// <summary>Restores the evaluation state exported by <see cref="Export"/> (recovery, before the replay).</summary>
    /// <param name="snapshot">The state.</param>
    public void Import(EvaluationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _states.Clear();
        _counts.Clear();
        _sequences.Clear();
        _open.Clear();
        _due.Clear();
        _registryRevision = null;
        _pending.Clear();
        _watch.Clear();
        _looked.Clear();
        _looking.Clear();
        _looked.UnionWith((snapshot.Looked ?? []).Select(AlarmRuleId.From));
        SystemSequence = snapshot.System;
        SystemStream = snapshot.SystemStream;
        foreach (var p in snapshot.Pending ?? [])
        {
            _pending[Key_(p.Rule, p.Device)] = new PendingRaise(p.Since, p.Priority, p.Cause, p.Immediate, p.TitleArgs);
        }

        foreach (var w in snapshot.Watch ?? [])
        {
            _watch.Add(Key_(w.Rule, w.Device));
        }

        foreach (var s in snapshot.States)
        {
            _states[Key_(s.Rule, s.Device)] = new StateEntry((Phase)s.Phase, s.Since, s.Cause);
        }

        foreach (var c in snapshot.Counts)
        {
            _counts.Set(Key_(c.Rule, c.Device), [.. c.Times]);
        }

        foreach (var q in snapshot.Sequences)
        {
            _sequences.Set(Key_(q.Rule, q.Device), new SequenceProgress(q.Position, q.StartedAt, q.Source is { } d ? DeviceId.From(d) : null));
        }

        foreach (var k in snapshot.Open)
        {
            _open.Add(Key_(k.Rule, k.Device));
        }
    }

    private static Key Key_(Guid rule, Guid? device) => new(AlarmRuleId.From(rule), device is { } d ? DeviceId.From(d) : null);

    /// <summary>Gets the number of expressions that failed at run time (each counted as false).</summary>
    public long EvaluationErrors { get; private set; }

    /// <summary>
    /// Gets or sets the sequence of the last <c>WP_SYS</c> record applied to the partition. Part of the snapshot, together with the state it led to, so a
    /// record delivered again is recognised and the ones after it are replayed. Partition worker only.
    /// </summary>
    public long SystemSequence { get; set; }

    /// <summary>Gets or sets the <c>WP_SYS</c> stream <see cref="SystemSequence"/> belongs to; <see langword="null"/> when unknown.</summary>
    public long? SystemStream { get; set; }

    /// <summary>Processes an input.</summary>
    /// <param name="input">The input.</param>
    /// <returns>The requests, in order.</returns>
    public IReadOnlyList<AlarmRequest> Process(AlarmInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var requests = new List<AlarmRequest>();
        switch (input)
        {
            case AlarmInput.EventInput e:
                OnEvent(e, requests);
                break;
            case AlarmInput.StateInput s:
                OnState(s, requests);
                break;
            case AlarmInput.HealthInput h:
                OnHealth(h, requests);
                break;
            case AlarmInput.TickInput t:
                OnTick(t, requests);
                break;
        }

        return requests;
    }

    /// <summary>
    /// An alarm record is replayed at recovery: the evaluation state becomes the one it had when it was written. Ticks are not in the log, so
    /// this is how a delay or a window that ended between two records is known; without it the first tick would raise the alarm again.
    /// </summary>
    /// <param name="kind">The record kind.</param>
    /// <param name="ruleId">The rule of the alarm.</param>
    /// <param name="source">The source of the alarm.</param>
    /// <param name="at">The time of the transition.</param>
    public void Recorded(string kind, AlarmRuleId ruleId, DeviceId? source, DateTimeOffset at)
    {
        var raised = kind is "alarm.raised" or "alarm.occurred";
        if ((!raised && kind != "alarm.resolved") || _index().Rules.FirstOrDefault(r => r.Rule.Id == ruleId)?.Rule is not { } rule)
        {
            return;
        }

        var key = new Key(ruleId, source);
        if (rule.Trigger is RuleTrigger.OnState or RuleTrigger.OnHealth)
        {
            if (!raised)
            {
                _states.Remove(key);
            }
            else if (_states.GetValueOrDefault(key)?.Phase != Phase.Active)
            {
                _states[key] = new StateEntry(Phase.Active, at, rule.Trigger is RuleTrigger.OnState ? "state" : "health");
            }

            return;
        }

        if (!raised)
        {
            _open.Remove(key);
            return;
        }

        if (_pending.TryGetValue(key, out var pending) && pending.Since <= at)
        {
            _pending.Remove(key);
        }

        if (rule.Trigger is RuleTrigger.OnSequence q)
        {
            // The window of a sequence that ends with an absent step closed on a tick. Times in the log have milliseconds, a snapshot has more.
            var progressKey = new Key(ruleId, q.SameDevice ? source : null);
            if (_sequences.GetValueOrDefault(progressKey) is { } progress && progress.Position == q.Steps.Count - 1 && q.Steps[progress.Position].Absent
                && (progress.StartedAt + q.Within - at).Duration() < TimeSpan.FromMilliseconds(1))
            {
                _sequences.Remove(progressKey);
            }
        }

        if (EndOf(rule.Trigger) is not EndMode.Immediate)
        {
            _open.Add(key);
        }
    }

    // ---- Events ----

    private void OnEvent(AlarmInput.EventInput e, List<AlarmRequest> requests)
    {
        foreach (var compiled in _index().ForEvent(e.Kind))
        {
            var rule = compiled.Rule;
            var source = e.Device;
            if (e.Replay && CreatedAfter(rule.Id, e.At))
            {
                // The rule did not exist yet: the first time, the event did nothing.
                continue;
            }

            if (!Eligible(compiled, source, e.At))
            {
                // A closed gate or a disabled rule still lets an event end an alarm that is open.
                EndOnEvent(compiled, source, e, requests);
                continue;
            }

            EndOnEvent(compiled, source, e, requests);
            switch (rule.Trigger)
            {
                case RuleTrigger.OnEvent t when t.Kinds.Contains(e.Kind):
                    if (!e.Replayed && Matches(compiled, "/trigger/payloadCondition", e) && RuleCondition(compiled, e.At, source, e.Payload))
                    {
                        Raise(compiled, source, e.At, e.Replay, "event", t.End, requests, TitleArgs(rule, e.Payload));
                    }

                    break;
                case RuleTrigger.OnCount c when c.Kinds.Contains(e.Kind):
                    if (!e.Replayed && Matches(compiled, "/trigger/payloadCondition", e) && RuleCondition(compiled, e.At, source, e.Payload))
                    {
                        Count(compiled, c, e, requests);
                    }

                    break;
                case RuleTrigger.OnSequence q:
                    if (!e.Replayed)
                    {
                        Sequence(compiled, q, e, requests);
                    }

                    break;
            }
        }
    }

    /// <summary>Whether a rule was created after a time: its id is a UUIDv7, which starts with the unix milliseconds of its creation.</summary>
    private static bool CreatedAfter(AlarmRuleId rule, DateTimeOffset at)
    {
        if (rule.Value.Version != 7)
        {
            return false;
        }

        var bytes = rule.Value.ToByteArray(bigEndian: true);
        long created = 0;
        for (var i = 0; i < 6; i++)
        {
            created = (created << 8) | bytes[i];
        }

        return created > at.ToUnixTimeMilliseconds();
    }

    private void EndOnEvent(CompiledRule compiled, DeviceId? source, AlarmInput.EventInput e, List<AlarmRequest> requests)
    {
        var end = EndOf(compiled.Rule.Trigger);
        if (end is not EndMode.OnEvent onEvent || !onEvent.Kinds.Contains(e.Kind))
        {
            return;
        }

        var key = new Key(compiled.Rule.Id, source);
        if (_pending.Remove(key))
        {
            // Ended within the start delay: no alarm, no record (ALM §10).
            return;
        }

        if (_open.Remove(key))
        {
            requests.Add(new AlarmRequest.Resolve(compiled.Rule.Id, source, e.At, e.Replay));
        }
    }

    private void Count(CompiledRule compiled, RuleTrigger.OnCount c, AlarmInput.EventInput e, List<AlarmRequest> requests)
    {
        var key = new Key(compiled.Rule.Id, c.PerDevice ? e.Device : null);
        if (!_counts.TryGetValue(key, out var window))
        {
            MakeRoom(_counts, key.Rule, w => w.Count == 0 ? DateTimeOffset.MinValue : w[^1]);
            _counts.Set(key, window = []);
        }

        window.RemoveAll(t => t < e.At - c.Within);
        window.Add(e.At);
        if (window.Count >= c.Count)
        {
            _counts.Remove(key);
            Raise(compiled, e.Device, e.At, e.Replay, "count", c.End, requests);
        }
    }

    private void Sequence(CompiledRule compiled, RuleTrigger.OnSequence q, AlarmInput.EventInput e, List<AlarmRequest> requests)
    {
        var key = new Key(compiled.Rule.Id, q.SameDevice ? e.Device : null);
        var progress = _sequences.GetValueOrDefault(key);
        if (progress is not null && e.At - progress.StartedAt > q.Within)
        {
            CompleteAbsentAtExpiry(compiled, q, progress, key, e.At, e.Replay, requests);
            progress = _sequences.GetValueOrDefault(key);
            if (progress is not null && e.At - progress.StartedAt > q.Within)
            {
                _sequences.Remove(key);
                progress = null;
            }
        }

        var steps = q.Steps;
        var position = progress?.Position ?? 0;
        if (position < steps.Count && steps[position].Absent)
        {
            if (StepMatches(compiled, q, position, e))
            {
                // The event the sequence needs to be absent happened: the sequence is broken; the event may still start a new one.
                _sequences.Remove(key);
                progress = null;
                position = 0;
            }
            else if (position + 1 < steps.Count && StepMatches(compiled, q, position + 1, e))
            {
                position++;
            }
            else
            {
                return;
            }
        }

        if (position >= steps.Count || !StepMatches(compiled, q, position, e) || !RuleCondition(compiled, e.At, e.Device, e.Payload))
        {
            return;
        }

        var next = new SequenceProgress(position + 1, progress?.StartedAt ?? e.At, e.Device);
        if (next.Position == steps.Count)
        {
            _sequences.Remove(key);
            Raise(compiled, e.Device, e.At, e.Replay, "sequence", q.End, requests);
        }
        else
        {
            if (progress is null)
            {
                MakeRoom(_sequences, key.Rule, p => p.StartedAt);
            }

            _sequences.Set(key, next);
        }
    }

    /// <summary>A sequence that ends with an absent step is complete when its window closes without the absent event.</summary>
    private void CompleteAbsentAtExpiry(CompiledRule compiled, RuleTrigger.OnSequence q, SequenceProgress progress, Key key, DateTimeOffset at, bool replay,
        List<AlarmRequest> requests)
    {
        if (progress.Position == q.Steps.Count - 1 && q.Steps[progress.Position].Absent && at - progress.StartedAt > q.Within)
        {
            _sequences.Remove(key);
            Raise(compiled, progress.Source, progress.StartedAt + q.Within, replay, "sequence", q.End, requests);
        }
    }

    private bool StepMatches(CompiledRule compiled, RuleTrigger.OnSequence q, int index, AlarmInput.EventInput e) =>
        q.Steps[index].Kinds.Contains(e.Kind) && Matches(compiled, $"/trigger/steps/{index}/payloadCondition", e);

    // ---- States and health ----

    private void OnState(AlarmInput.StateInput s, List<AlarmRequest> requests)
    {
        var seen = new HashSet<AlarmRuleId>();
        var index = _index();
        foreach (var compiled in s.Changed.SelectMany(index.ForProperty).Concat(index.OverallRules).Concat(index.RegistryRules))
        {
            if (seen.Add(compiled.Rule.Id))
            {
                Evaluate(compiled, s.Device, s.At, s.Replay, requests);
            }
        }
    }

    private void OnHealth(AlarmInput.HealthInput h, List<AlarmRequest> requests)
    {
        foreach (var compiled in _index().HealthRules)
        {
            Evaluate(compiled, h.Device, h.At, h.Replay, requests, h);
        }
    }

    private void Evaluate(CompiledRule compiled, DeviceId device, DateTimeOffset at, bool replay, List<AlarmRequest> requests, AlarmInput.HealthInput? health = null)
    {
        switch (compiled.Rule.Trigger)
        {
            case RuleTrigger.OnState state:
                if (compiled.TimeDependent || compiled.RegistryDependent)
                {
                    // Re-evaluated on ticks, so that `now`, calendar edges and changes of the registry take effect without a new record (ALM §10).
                    _watch.Add(new Key(compiled.Rule.Id, device));
                }

                Advance(compiled, device, at, replay, StateCondition(compiled, "/trigger/condition", device, at), "state", requests);
                break;
            case RuleTrigger.OnHealth when health is not null:
                if (_devices.IsServerUnavailable(device))
                {
                    // The server is unavailable: its own health alarm covers it, its devices do not flood (ALM-U-105).
                    break;
                }

                Advance(compiled, device, at, replay, HealthCondition(compiled, (RuleTrigger.OnHealth)compiled.Rule.Trigger, device, health, at), "health", requests);
                break;
            case RuleTrigger.OnEvent or RuleTrigger.OnCount or RuleTrigger.OnSequence when EndOf(compiled.Rule.Trigger) is EndMode.OnCondition:
                EndOnCondition(compiled, device, at, replay, requests);
                break;
        }
    }

    private bool StateCondition(CompiledRule compiled, string path, DeviceId device, DateTimeOffset at) =>
        Eligible(compiled, device, at) && Eval(compiled, path, device, at, null) && RuleCondition(compiled, at, device, null);

    private bool HealthCondition(CompiledRule compiled, RuleTrigger.OnHealth trigger, DeviceId device, AlarmInput.HealthInput health, DateTimeOffset at)
    {
        if (!Eligible(compiled, device, at) || !RuleCondition(compiled, at, device, null))
        {
            return false;
        }

        return trigger.Connectivity.Contains(health.Connectivity)
            || (health.Faults.Count > 0 && (trigger.AnyFaults.Contains("*") || health.Faults.Any(f => trigger.AnyFaults.Contains(f))));
    }

    private void EndOnCondition(CompiledRule compiled, DeviceId device, DateTimeOffset at, bool replay, List<AlarmRequest> requests)
    {
        var key = new Key(compiled.Rule.Id, device);
        if (_pending.ContainsKey(key) && Eval(compiled, CompiledRule.EndCondition, device, at, null))
        {
            // Ended within the start delay: no alarm, no record (ALM §10).
            _pending.Remove(key);
            return;
        }

        if (_open.Contains(key) && Eval(compiled, CompiledRule.EndCondition, device, at, null))
        {
            _open.Remove(key);
            requests.Add(new AlarmRequest.Resolve(compiled.Rule.Id, device, at, replay));
        }
    }

    /// <summary>The state machine of (rule, device): Normal → PendingStart → Active → PendingEnd → Normal.</summary>
    private void Advance(CompiledRule compiled, DeviceId device, DateTimeOffset at, bool replay, bool condition, string cause, List<AlarmRequest> requests)
    {
        var rule = compiled.Rule;
        var key = new Key(rule.Id, device);
        var effective = _overrides.Resolve(rule, device);
        var entry = _states.GetValueOrDefault(key) ?? new StateEntry(Phase.Normal, at, cause);
        switch (entry.Phase)
        {
            case Phase.Normal when condition:
                if (effective.StartDelay <= TimeSpan.Zero)
                {
                    _states[key] = new StateEntry(Phase.Active, at, cause);
                    requests.Add(new AlarmRequest.Raise(rule.Id, device, at, replay, PriorityAt(rule, effective, at), cause) { Procedure = effective.Procedure });
                }
                else
                {
                    _states[key] = new StateEntry(Phase.PendingStart, at, cause);
                }

                break;
            case Phase.PendingStart when !condition:
                _states.Remove(key);
                break;
            case Phase.PendingStart when at - entry.Since >= effective.StartDelay:
                _states[key] = new StateEntry(Phase.Active, at, cause);
                requests.Add(new AlarmRequest.Raise(rule.Id, device, at, replay, PriorityAt(rule, effective, at), cause) { Procedure = effective.Procedure });
                break;
            case Phase.Active when !condition:
                if (effective.EndDelay <= TimeSpan.Zero)
                {
                    _states.Remove(key);
                    requests.Add(new AlarmRequest.Resolve(rule.Id, device, at, replay));
                }
                else
                {
                    _states[key] = new StateEntry(Phase.PendingEnd, at, cause);
                }

                break;
            case Phase.PendingEnd when condition:
                _states[key] = new StateEntry(Phase.Active, at, cause);
                break;
            case Phase.PendingEnd when at - entry.Since >= effective.EndDelay:
                _states.Remove(key);
                requests.Add(new AlarmRequest.Resolve(rule.Id, device, at, replay));
                break;
        }
    }

    // ---- Ticks ----

    private void OnTick(AlarmInput.TickInput t, List<AlarmRequest> requests)
    {
        var rules = _index().Rules.ToDictionary(r => r.Rule.Id);

        // Rules deleted or disabled and devices deleted lose their evaluation state; the lifecycle ends their alarms (ALM-U-100…103).
        var keys = _states.Keys.Concat(_counts.Select(p => p.Key)).Concat(_sequences.Select(p => p.Key)).Concat(_open).Concat(_watch).Concat(_pending.Keys).ToList();
        foreach (var rule in keys.Select(k => k.Rule).Distinct().Where(r => rules.GetValueOrDefault(r) is not { Rule.Enabled: true }).ToList())
        {
            Forget(rule);
        }

        foreach (var device in keys.Select(k => k.Device).OfType<DeviceId>().Distinct().Where(d => _facts.Find(d) is null).ToList())
        {
            Forget(device);
        }

        // Window expiry of sequences that end with an absent step.
        foreach (var (key, progress) in _sequences.ToList())
        {
            if (rules.GetValueOrDefault(key.Rule) is { Rule.Trigger: RuleTrigger.OnSequence q } compiled)
            {
                CompleteAbsentAtExpiry(compiled, q, progress, key, t.At, t.Replay, requests);
            }
        }

        // Start delays of event alarms: raised once the delay passed without an end (ALM §10).
        foreach (var (key, pending) in _pending.OrderBy(p => p.Value.Since).ThenBy(p => p.Key.Rule.Value).ThenBy(p => p.Key.Device?.Value).ToList())
        {
            if (rules.GetValueOrDefault(key.Rule) is not { } compiled || !Eligible(compiled, key.Device, t.At))
            {
                _pending.Remove(key);
                continue;
            }

            var delay = DelaysOf(compiled.Rule, key.Device).StartDelay;
            if (t.At - pending.Since >= delay)
            {
                _pending.Remove(key);
                Emit(compiled.Rule, key.Device, pending.Since + delay, t.Replay, pending.Priority, pending.Cause, pending.Immediate, requests, pending.TitleArgs);
            }
        }

        // Forget watched pairs whose rule is gone or no longer depends on time or the registry, or whose device is gone.
        _watch.RemoveWhere(k => rules.GetValueOrDefault(k.Rule) is not { Rule.Trigger: RuleTrigger.OnState } watched || !(watched.TimeDependent || watched.RegistryDependent) || k.Device is not { } d || _facts.Find(d) is null);

        // What reads the registry is due once after each change of it, not on every tick.
        var open = _open.Union(_pending.Keys).ToList();
        if (_registryRevision != _facts.Revision)
        {
            _registryRevision = _facts.Revision;
            _due.UnionWith(_watch.Where(k => rules[k.Rule].RegistryDependent));
            _due.UnionWith(open.Where(k => rules.GetValueOrDefault(k.Rule)?.EndRegistryDependent == true));
        }

        // Delays and time-dependent conditions of the (rule, device) pairs in progress or watched, within the budget, round-robin.
        var pairs = _states.Keys.Union(_watch.Where(k => rules[k.Rule].TimeDependent)).Union(open.Where(k => rules.GetValueOrDefault(k.Rule)?.EndTimeDependent == true))
            .Union(_due).OrderBy(k => k.Rule.Value).ThenBy(k => k.Device?.Value).ToList();
        var budget = Math.Min(_tickBudget - LookAtDevices(t, rules, requests), pairs.Count);
        for (var i = 0; i < budget; i++)
        {
            var key = pairs[(_tickCursor + i) % pairs.Count];
            _due.Remove(key);
            if (key.Device is not { } device || !rules.TryGetValue(key.Rule, out var compiled))
            {
                continue;
            }

            if (compiled.Rule.Trigger is RuleTrigger.OnState or RuleTrigger.OnHealth)
            {
                var entry = _states.GetValueOrDefault(key);
                var condition = compiled.Rule.Trigger is RuleTrigger.OnState
                    ? StateCondition(compiled, "/trigger/condition", device, t.At)
                    : Eligible(compiled, device, t.At) && entry?.Phase is Phase.Active or Phase.PendingStart;
                Advance(compiled, device, t.At, t.Replay, condition, entry?.Cause ?? "state", requests);
            }
            else
            {
                EndOnCondition(compiled, device, t.At, t.Replay, requests);
            }
        }

        _tickCursor = pairs.Count == 0 ? 0 : (_tickCursor + budget) % pairs.Count;
    }

    /// <summary>
    /// A rule that the program installed looks once at the devices as they are (ALM §4.4): the first device of a type makes its rules, and its first
    /// records came before them. Done is noted in the snapshot, with the state it led to; a node that stops before looks again, and what was raised stays so.
    /// </summary>
    /// <returns>How many pairs were looked at: at most half of the budget of a tick.</returns>
    private int LookAtDevices(AlarmInput.TickInput t, Dictionary<AlarmRuleId, CompiledRule> rules, List<AlarmRequest> requests)
    {
        if (t.Replay || t.Partition is not { } partition)
        {
            return 0;
        }

        // Version 1: whatever a person saved since is theirs, switched on or not.
        bool Looks(CompiledRule r) => r.Rule is { Enabled: true, TemplateKey: not null, Version: 1, Trigger: RuleTrigger.OnState or RuleTrigger.OnHealth };
        _looked.RemoveWhere(r => !rules.ContainsKey(r));
        foreach (var gone in _looking.Keys.Where(r => !rules.TryGetValue(r, out var rule) || !Looks(rule)).ToList())
        {
            _looking.Remove(gone);
        }

        foreach (var rule in rules.Values.Where(r => Looks(r) && !_looked.Contains(r.Rule.Id) && !_looking.ContainsKey(r.Rule.Id)))
        {
            _looking[rule.Rule.Id] = new Queue<DeviceId>(_facts.InPartition(partition));
        }

        var count = 0;
        foreach (var (id, devices) in _looking.OrderBy(l => l.Key.Value).ToList())
        {
            for (; count < Math.Max(1, _tickBudget / 2) && devices.TryDequeue(out var device); count++)
            {
                Look(rules[id], device, t.At, requests);
            }

            if (devices.Count == 0)
            {
                _looking.Remove(id);
                _looked.Add(id);
            }
        }

        return count;
    }

    private void Look(CompiledRule compiled, DeviceId device, DateTimeOffset at, List<AlarmRequest> requests)
    {
        // A record that came since the rule is there was evaluated as always.
        if (_states.ContainsKey(new Key(compiled.Rule.Id, device)) || _devices.Now(device) is not { } now)
        {
            return;
        }

        var (holds, since, cause) = (false, now.UpdatedAt, "state");
        if (compiled.Rule.Trigger is RuleTrigger.OnHealth health)
        {
            holds = !_devices.IsServerUnavailable(device) && HealthCondition(compiled, health, device, new AlarmInput.HealthInput(device, now.Connectivity, now.Faults, at), at);
            (since, cause) = (health.Connectivity.Contains(now.Connectivity) ? now.ConnectivitySince ?? since : since, "health");
        }
        else
        {
            if (compiled.TimeDependent || compiled.RegistryDependent)
            {
                _watch.Add(new Key(compiled.Rule.Id, device));
            }

            holds = StateCondition(compiled, "/trigger/condition", device, at);
        }

        if (holds)
        {
            since = since < at ? since : at;
            Advance(compiled, device, since, false, true, cause, requests);
            if (_overrides.Resolve(compiled.Rule, device).StartDelay is var delay && delay > TimeSpan.Zero && since + delay <= at)
            {
                // The start delay is over already: raised as of when it ended.
                Advance(compiled, device, since + delay, false, true, cause, requests);
            }
        }
    }

    /// <summary>Drops the evaluation state of a rule (the rule was deleted or disabled; its alarms are resolved by the caller).</summary>
    /// <param name="rule">The rule.</param>
    public void Forget(AlarmRuleId rule)
    {
        foreach (var key in _states.Keys.Where(k => k.Rule == rule).ToList())
        {
            _states.Remove(key);
        }

        foreach (var key in _counts.ToList().Where(p => p.Key.Rule == rule).Select(p => p.Key))
        {
            _counts.Remove(key);
        }

        foreach (var key in _sequences.ToList().Where(p => p.Key.Rule == rule).Select(p => p.Key))
        {
            _sequences.Remove(key);
        }

        _open.RemoveWhere(k => k.Rule == rule);
        _watch.RemoveWhere(k => k.Rule == rule);
        foreach (var key in _pending.Keys.Where(k => k.Rule == rule).ToList())
        {
            _pending.Remove(key);
        }
    }

    /// <summary>Drops the evaluation state of a device (the device was deleted; its alarms are closed by the caller).</summary>
    /// <param name="device">The device.</param>
    public void Forget(DeviceId device)
    {
        foreach (var key in _states.Keys.Where(k => k.Device == device).ToList())
        {
            _states.Remove(key);
        }

        foreach (var key in _counts.ToList().Where(p => p.Key.Device == device).Select(p => p.Key))
        {
            _counts.Remove(key);
        }

        foreach (var key in _sequences.ToList().Where(p => p.Key.Device == device).Select(p => p.Key))
        {
            _sequences.Remove(key);
        }

        _open.RemoveWhere(k => k.Device == device);
        _watch.RemoveWhere(k => k.Device == device);
        foreach (var key in _pending.Keys.Where(k => k.Device == device).ToList())
        {
            _pending.Remove(key);
        }
    }

    // ---- Helpers ----

    /// <summary>Whether a rule applies to a source at a time: enabled (with overrides), in scope, device enabled, calendar gate open.</summary>
    private bool Eligible(CompiledRule compiled, DeviceId? device, DateTimeOffset at)
    {
        var rule = compiled.Rule;
        if (device is null)
        {
            if (!rule.Scope.System || !rule.Enabled)
            {
                return false;
            }
        }
        else if (_facts.Find(device.Value) is not { Enabled: true } facts || (facts.Maintenance && !rule.EvaluateInMaintenance)
            || !_scope.Matches(rule.Scope, device.Value) || !_overrides.Resolve(rule, device.Value).Enabled)
        {
            // Devices in maintenance are skipped unless the rule asks otherwise (ALM-U-104).
            return false;
        }

        return rule.ActiveCalendar is not { } calendar || _calendars.IsActive(calendar, at) != rule.ActiveCalendarInverted;
    }

    private int PriorityAt(AlarmRule rule, EffectiveRule effective, DateTimeOffset at)
    {
        foreach (var byCalendar in rule.PriorityByCalendar)
        {
            if (_calendars.IsActive(byCalendar.Calendar, at))
            {
                return byCalendar.Priority;
            }
        }

        return effective.Priority;
    }

    private EffectiveRule DelaysOf(AlarmRule rule, DeviceId? source) =>
        source is { } d ? _overrides.Resolve(rule, d) : new EffectiveRule(rule.Enabled, rule.Priority, rule.StartDelay, rule.EndDelay, rule.Procedure);

    private void Raise(CompiledRule compiled, DeviceId? source, DateTimeOffset at, bool replay, string cause, EndMode end, List<AlarmRequest> requests,
        IReadOnlyDictionary<string, string>? titleArgs = null)
    {
        var rule = compiled.Rule;
        var effective = DelaysOf(rule, source);
        var priority = PriorityAt(rule, effective, at);
        if (effective.StartDelay > TimeSpan.Zero)
        {
            // Event triggers with a start delay: raised only if not ended within the delay (ALM §10). A repeat while waiting changes nothing.
            _pending.TryAdd(new Key(rule.Id, source), new PendingRaise(at, priority, cause, end is EndMode.Immediate, titleArgs));
            return;
        }

        Emit(rule, source, at, replay, priority, cause, end is EndMode.Immediate, requests, titleArgs);
    }

    /// <summary>The title arguments of an event raise: the payload members the rule names, as text: scalars only, and never personal ones, because everybody who sees the alarm or gets its message reads the title.</summary>
    private static Dictionary<string, string>? TitleArgs(AlarmRule rule, Watchpoint.Expressions.Contracts.IExprObject? payload)
    {
        if (rule.Display.TitleArgs is not { Count: > 0 } names || payload is null)
        {
            return null;
        }

        var args = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (payload.TryGetMember("payload." + name, out var value) && TitleText(value) is { } text && (payload as PayloadObject)?.IsPersonal(name) != true)
            {
                args[name] = text;
            }
        }

        return args.Count == 0 ? null : args;
    }

    private static string? TitleText(Watchpoint.Kernel.Values.WpValue value) => value.Kind switch
    {
        Watchpoint.Kernel.Values.WpValueKind.String => value.AsString(),
        Watchpoint.Kernel.Values.WpValueKind.Enum => value.AsEnum(),
        Watchpoint.Kernel.Values.WpValueKind.Null or Watchpoint.Kernel.Values.WpValueKind.List or Watchpoint.Kernel.Values.WpValueKind.Object => null,
        _ => value.ToString()[(value.ToString().IndexOf(':', StringComparison.Ordinal) + 1)..],
    };

    private void Emit(AlarmRule rule, DeviceId? source, DateTimeOffset at, bool replay, int priority, string cause, bool immediate, List<AlarmRequest> requests,
        IReadOnlyDictionary<string, string>? titleArgs = null)
    {
        requests.Add(new AlarmRequest.Raise(rule.Id, source, at, replay, priority, cause) { Procedure = DelaysOf(rule, source).Procedure, TitleArgs = titleArgs });
        if (immediate)
        {
            requests.Add(new AlarmRequest.Resolve(rule.Id, source, at, replay));
        }
        else
        {
            _open.Add(new Key(rule.Id, source));
        }
    }

    /// <summary>Keeps a composite rule within its bound: when a new key would exceed it, the oldest tenth of the rule's keys is dropped (log 2620).</summary>
    private void MakeRoom<T>(RuleKeyed<T> map, AlarmRuleId rule, Func<T, DateTimeOffset> lastSeen)
        where T : class
    {
        var count = map.CountFor(rule);
        if (count < _maxKeysPerRule)
        {
            return;
        }

        var keep = Math.Max(0, (_maxKeysPerRule * 9 / 10) - 1);
        var evicted = map.ToList().Where(p => p.Key.Rule == rule).OrderBy(p => lastSeen(p.Value)).ThenBy(p => p.Key.Device?.Value).Take(count - keep).Select(p => p.Key).ToList();
        foreach (var key in evicted)
        {
            map.Remove(key);
        }

        _onEvicted?.Invoke(rule, evicted.Count);
    }

    private bool Matches(CompiledRule compiled, string path, AlarmInput.EventInput e) =>
        compiled.At(path) is not { } expression || Run(compiled, expression, e.At, e.Device, e.Payload);

    private bool RuleCondition(CompiledRule compiled, DateTimeOffset at, DeviceId? device, IExprObject? payload) =>
        compiled.At("/condition") is not { } expression || Run(compiled, expression, at, device, payload);

    private bool Eval(CompiledRule compiled, string path, DeviceId device, DateTimeOffset at, IExprObject? payload) =>
        compiled.At(path) is { } expression && Run(compiled, expression, at, device, payload);

    private bool Run(CompiledRule compiled, CompiledExpression expression, DateTimeOffset at, DeviceId? device, IExprObject? payload)
    {
        var context = new EvaluationContext(at, _zone(), device, device is { } d ? _devices.Find(d, at) : null, payload, _calendars, _devices);
        var result = expression.Evaluate(context);
        if (result.ErrorCode is { } code)
        {
            EvaluationErrors++;
            _onError?.Invoke(compiled.Rule.Id, code);
            return false;
        }

        return result.AsCondition();
    }

    private static EndMode? EndOf(RuleTrigger trigger) => trigger switch
    {
        RuleTrigger.OnEvent e => e.End,
        RuleTrigger.OnCount c => c.End,
        RuleTrigger.OnSequence q => q.End,
        _ => null,
    };

    private readonly record struct Key(AlarmRuleId Rule, DeviceId? Device);

    private enum Phase
    {
        Normal,
        PendingStart,
        Active,
        PendingEnd,
    }

    private sealed record StateEntry(Phase Phase, DateTimeOffset Since, string Cause);

    private sealed record SequenceProgress(int Position, DateTimeOffset StartedAt, DeviceId? Source);

    private sealed record PendingRaise(DateTimeOffset Since, int Priority, string Cause, bool Immediate, IReadOnlyDictionary<string, string>? TitleArgs = null);

    /// <summary>A map keyed by (rule, source) that counts the keys of each rule, for the composite bound.</summary>
    private sealed class RuleKeyed<T> : IEnumerable<KeyValuePair<Key, T>>
        where T : class
    {
        private readonly Dictionary<Key, T> _map = [];
        private readonly Dictionary<AlarmRuleId, int> _perRule = [];

        public bool TryGetValue(Key key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out T value) => _map.TryGetValue(key, out value);

        public T? GetValueOrDefault(Key key) => _map.GetValueOrDefault(key);

        public int CountFor(AlarmRuleId rule) => _perRule.GetValueOrDefault(rule);

        public void Set(Key key, T value)
        {
            if (_map.TryAdd(key, value))
            {
                _perRule[key.Rule] = CountFor(key.Rule) + 1;
            }
            else
            {
                _map[key] = value;
            }
        }

        public bool Remove(Key key)
        {
            if (!_map.Remove(key))
            {
                return false;
            }

            var left = CountFor(key.Rule) - 1;
            if (left == 0)
            {
                _perRule.Remove(key.Rule);
            }
            else
            {
                _perRule[key.Rule] = left;
            }

            return true;
        }

        public void Clear()
        {
            _map.Clear();
            _perRule.Clear();
        }

        public IEnumerator<KeyValuePair<Key, T>> GetEnumerator() => _map.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
