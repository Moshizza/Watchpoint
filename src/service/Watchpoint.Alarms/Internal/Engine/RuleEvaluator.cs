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
    private readonly SiteTimeZone _zone;
    private readonly int _tickBudget;
    private readonly Action<AlarmRuleId, string>? _onError;

    private readonly Dictionary<Key, StateEntry> _states = [];
    private readonly Dictionary<Key, List<DateTimeOffset>> _counts = [];
    private readonly Dictionary<Key, SequenceProgress> _sequences = [];
    private readonly HashSet<Key> _open = [];
    private int _tickCursor;

    /// <summary>Initializes a new instance of the <see cref="RuleEvaluator"/> class.</summary>
    /// <param name="index">The current rule index (swapped atomically by the owner).</param>
    /// <param name="scope">The scope resolver.</param>
    /// <param name="overrides">The override resolver.</param>
    /// <param name="facts">The registry.</param>
    /// <param name="devices">The device state for expressions.</param>
    /// <param name="calendars">The calendars.</param>
    /// <param name="zone">The site time zone.</param>
    /// <param name="tickBudget">The most (rule, device) pairs a tick evaluates (<c>Alarms:TickBudget</c>).</param>
    /// <param name="onError">Called for each evaluation that failed at run time (counted as false).</param>
    public RuleEvaluator(Func<RuleIndex> index, ScopeResolver scope, OverrideResolver overrides, IDeviceFactsSource facts, IAlarmDeviceSource devices,
        ICalendarProbe calendars, SiteTimeZone zone, int tickBudget = 5000, Action<AlarmRuleId, string>? onError = null)
    {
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
        [.. _open.Select(k => new KeySnapshot(k.Rule.Value, k.Device?.Value))]);

    /// <summary>Restores the evaluation state exported by <see cref="Export"/> (recovery, before the replay).</summary>
    /// <param name="snapshot">The state.</param>
    public void Import(EvaluationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _states.Clear();
        _counts.Clear();
        _sequences.Clear();
        _open.Clear();
        foreach (var s in snapshot.States)
        {
            _states[Key_(s.Rule, s.Device)] = new StateEntry((Phase)s.Phase, s.Since, s.Cause);
        }

        foreach (var c in snapshot.Counts)
        {
            _counts[Key_(c.Rule, c.Device)] = [.. c.Times];
        }

        foreach (var q in snapshot.Sequences)
        {
            _sequences[Key_(q.Rule, q.Device)] = new SequenceProgress(q.Position, q.StartedAt, q.Source is { } d ? DeviceId.From(d) : null);
        }

        foreach (var k in snapshot.Open)
        {
            _open.Add(Key_(k.Rule, k.Device));
        }
    }

    private static Key Key_(Guid rule, Guid? device) => new(AlarmRuleId.From(rule), device is { } d ? DeviceId.From(d) : null);

    /// <summary>Gets the number of expressions that failed at run time (each counted as false).</summary>
    public long EvaluationErrors { get; private set; }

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

    // ---- Events ----

    private void OnEvent(AlarmInput.EventInput e, List<AlarmRequest> requests)
    {
        foreach (var compiled in _index().ForEvent(e.Kind))
        {
            var rule = compiled.Rule;
            var source = e.Device;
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
                        Raise(compiled, source, e.At, e.Replay, "event", t.End, requests);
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

    private void EndOnEvent(CompiledRule compiled, DeviceId? source, AlarmInput.EventInput e, List<AlarmRequest> requests)
    {
        var end = EndOf(compiled.Rule.Trigger);
        if (end is EndMode.OnEvent onEvent && onEvent.Kinds.Contains(e.Kind) && _open.Remove(new Key(compiled.Rule.Id, source)))
        {
            requests.Add(new AlarmRequest.Resolve(compiled.Rule.Id, source, e.At, e.Replay));
        }
    }

    private void Count(CompiledRule compiled, RuleTrigger.OnCount c, AlarmInput.EventInput e, List<AlarmRequest> requests)
    {
        var key = new Key(compiled.Rule.Id, c.PerDevice ? e.Device : null);
        if (!_counts.TryGetValue(key, out var window))
        {
            _counts[key] = window = [];
        }

        window.RemoveAll(t => t < e.At - c.Within);
        window.Add(e.At);
        if (window.Count >= c.Count)
        {
            window.Clear();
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
            _sequences[key] = next;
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
        foreach (var property in s.Changed)
        {
            foreach (var compiled in _index().ForProperty(property))
            {
                if (seen.Add(compiled.Rule.Id))
                {
                    Evaluate(compiled, s.Device, s.At, s.Replay, requests);
                }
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
                Advance(compiled, device, at, replay, StateCondition(compiled, "/trigger/condition", device, at), "state", requests);
                break;
            case RuleTrigger.OnHealth when health is not null:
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
        if (_open.Contains(key) && Eval(compiled, "/trigger/end/condition", device, at, null))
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
                    requests.Add(new AlarmRequest.Raise(rule.Id, device, at, replay, PriorityAt(rule, effective, at), cause));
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
                requests.Add(new AlarmRequest.Raise(rule.Id, device, at, replay, PriorityAt(rule, effective, at), cause));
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
        // Window expiry of sequences that end with an absent step.
        foreach (var (key, progress) in _sequences.ToList())
        {
            var compiled = _index().Rules.FirstOrDefault(r => r.Rule.Id == key.Rule);
            if (compiled?.Rule.Trigger is RuleTrigger.OnSequence q)
            {
                CompleteAbsentAtExpiry(compiled, q, progress, key, t.At, t.Replay, requests);
            }
        }

        // Delays and time-dependent conditions of the (rule, device) pairs in progress, within the budget, round-robin.
        var pairs = _states.Keys.OrderBy(k => k.Rule.Value).ThenBy(k => k.Device?.Value).ToList();
        var budget = Math.Min(_tickBudget, pairs.Count);
        var rules = _index().Rules.ToDictionary(r => r.Rule.Id);
        for (var i = 0; i < budget; i++)
        {
            var key = pairs[(_tickCursor + i) % pairs.Count];
            if (key.Device is { } device && rules.TryGetValue(key.Rule, out var compiled) && compiled.Rule.Trigger is RuleTrigger.OnState or RuleTrigger.OnHealth)
            {
                var entry = _states[key];
                var condition = compiled.Rule.Trigger is RuleTrigger.OnState
                    ? StateCondition(compiled, "/trigger/condition", device, t.At)
                    : entry.Phase is Phase.Active or Phase.PendingStart;
                Advance(compiled, device, t.At, t.Replay, condition, entry.Cause, requests);
            }
        }

        _tickCursor = pairs.Count == 0 ? 0 : (_tickCursor + budget) % pairs.Count;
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
        else if (_facts.Find(device.Value) is not { Enabled: true } || !_scope.Matches(rule.Scope, device.Value) || !_overrides.Resolve(rule, device.Value).Enabled)
        {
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

    private void Raise(CompiledRule compiled, DeviceId? source, DateTimeOffset at, bool replay, string cause, EndMode end, List<AlarmRequest> requests)
    {
        var rule = compiled.Rule;
        var priority = source is { } d ? PriorityAt(rule, _overrides.Resolve(rule, d), at) : PriorityAt(rule, new EffectiveRule(rule.Enabled, rule.Priority, rule.StartDelay, rule.EndDelay, rule.Procedure), at);
        requests.Add(new AlarmRequest.Raise(rule.Id, source, at, replay, priority, cause));
        if (end is EndMode.Immediate)
        {
            requests.Add(new AlarmRequest.Resolve(rule.Id, source, at, replay));
        }
        else
        {
            _open.Add(new Key(rule.Id, source));
        }
    }

    private bool Matches(CompiledRule compiled, string path, AlarmInput.EventInput e) =>
        compiled.At(path) is not { } expression || Run(compiled, expression, e.At, e.Device, e.Payload);

    private bool RuleCondition(CompiledRule compiled, DateTimeOffset at, DeviceId? device, IExprObject? payload) =>
        compiled.At("/condition") is not { } expression || Run(compiled, expression, at, device, payload);

    private bool Eval(CompiledRule compiled, string path, DeviceId device, DateTimeOffset at, IExprObject? payload) =>
        compiled.At(path) is { } expression && Run(compiled, expression, at, device, payload);

    private bool Run(CompiledRule compiled, CompiledExpression expression, DateTimeOffset at, DeviceId? device, IExprObject? payload)
    {
        var context = new EvaluationContext(at, _zone, device, device is { } d ? _devices.Find(d) : null, payload, _calendars, _devices);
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
}
