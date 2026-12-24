using Watchpoint.Events.Contracts;
using Watchpoint.Health.Contracts;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Health.Internal.Thresholds;

/// <summary>A status change of an item's metric (or of the state the item reports), the source of a system event (HLT-U-014).</summary>
/// <param name="ItemId">The item id.</param>
/// <param name="Metric">The metric key, or <see cref="ThresholdEvaluator.StateMetric"/> for a reported state.</param>
/// <param name="Value">The value at the transition (0 for a reported state).</param>
/// <param name="From">The previous status.</param>
/// <param name="To">The new status.</param>
/// <param name="Threshold">The threshold crossed, or null.</param>
/// <param name="Unit">The metric unit, or null.</param>
/// <param name="At">When it happened.</param>
internal sealed record HealthTransition(string ItemId, string Metric, decimal Value, HealthStatus From, HealthStatus To, decimal? Threshold, string? Unit, DateTimeOffset At)
{
    /// <summary>The system event kind: <c>health.error</c>, <c>health.warning</c> or <c>health.recovered</c> (spec HLT §5).</summary>
    public string EventKind => To switch
    {
        HealthStatus.Error => HealthEventKinds.Error,
        HealthStatus.Warning => HealthEventKinds.Warning,
        _ => HealthEventKinds.Recovered,
    };
}

/// <summary>The current status of an item's metric (or of the state the item reports).</summary>
/// <param name="ItemId">The item id.</param>
/// <param name="Metric">The metric key, or <see cref="ThresholdEvaluator.StateMetric"/>.</param>
/// <param name="Status">The status after sustain and hysteresis.</param>
/// <param name="Value">The value (0 for a reported state).</param>
/// <param name="Threshold">The threshold of <paramref name="Status"/>, or null.</param>
/// <param name="Unit">The metric unit, or null.</param>
internal sealed record HealthLevel(string ItemId, string Metric, HealthStatus Status, decimal Value, decimal? Threshold, string? Unit);

/// <summary>The system event kinds raised on status transitions (spec HLT §5).</summary>
internal static class HealthEventKinds
{
    public const string Warning = "health.warning";
    public const string Error = "health.error";
    public const string Recovered = "health.recovered";

    private static readonly (string Name, string Type)[] _fields =
        [("item", "string"), ("metric", "string"), ("value", "number"), ("from", "string"), ("to", "string"), ("threshold", "number"), ("unit", "string")];

    // The id of a node item names its node.
    private static readonly string[] _subject = ["item", "metric"];

    /// <summary>Gets the definitions the module declares to the system event catalogue.</summary>
    public static SystemEventDefinition[] Definitions =>
    [
        SystemEventDefinition.Create(Warning, Severity.Warning, [], _fields).About(_subject),
        SystemEventDefinition.Create(Error, Severity.Fault, [], _fields).About(_subject),
        SystemEventDefinition.Create(Recovered, Severity.Normal, [], _fields).About(_subject),
    ];
}

/// <summary>
/// Applies thresholds to readings with sustain durations and hysteresis (spec HLT §5, HLT-U-013): a breach raises the status
/// once it lasted the rule's sustain (at once for immediate rules); the status goes down only after the value stayed 10 %
/// on the safe side of the threshold for <see cref="ThresholdRule.RecoveryHold"/>. Not thread-safe: one evaluation at a time.
/// </summary>
internal sealed class ThresholdEvaluator
{
    /// <summary>The metric name of transitions of a state the item reports itself.</summary>
    public const string StateMetric = "state";

    private static readonly TimeSpan _forgetAfter = TimeSpan.FromHours(1);

    private readonly Func<ThresholdSet> _thresholds;
    private readonly Dictionary<(string Item, string Metric), MetricState> _states = [];

    /// <summary>Creates an evaluator.</summary>
    /// <param name="thresholds">The rules in force, read at each evaluation (the document can change).</param>
    public ThresholdEvaluator(Func<ThresholdSet> thresholds) => _thresholds = thresholds;

    /// <summary>Evaluates the readings of one snapshot.</summary>
    /// <param name="readings">The readings.</param>
    /// <param name="at">The snapshot time.</param>
    /// <returns>The items with their statuses and the transitions, in reading order.</returns>
    public (IReadOnlyList<HealthItem> Items, IReadOnlyList<HealthTransition> Transitions) Evaluate(IEnumerable<HealthReading> readings, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(readings);
        var thresholds = _thresholds();
        var items = new List<HealthItem>();
        var transitions = new List<HealthTransition>();
        foreach (var reading in readings)
        {
            var status = HealthStatus.Ok;
            var metrics = new List<HealthMetric>(reading.Metrics.Count);
            foreach (var metric in reading.Metrics)
            {
                var rule = thresholds.Find(metric.Metric);
                var warning = rule?.Warning ?? metric.Warning;
                var error = rule?.Error ?? metric.Error;
                metrics.Add(new HealthMetric(metric.Metric, metric.Value, metric.Unit, warning, error));
                if (rule is null || (warning is null && error is null))
                {
                    continue;
                }

                var level = Advance(reading.ItemId, metric, rule, warning, error, at, transitions);
                status = HealthStatuses.Worst(status, level);
            }

            if (reading.State is { } reported)
            {
                status = HealthStatuses.Worst(status, Report(reading.ItemId, reported, reading.Undecided, at, transitions));
            }

            items.Add(new HealthItem(reading.ItemId, reading.Category, reading.Label, status, metrics, reading.Message, reading.HelpKey, at));
        }

        Forget(at);
        return (items, transitions);
    }

    /// <summary>The statuses of the metrics and states measured at <paramref name="at"/>; an unknown or undecided state is left out.</summary>
    /// <param name="items">The items to return.</param>
    /// <param name="at">The time of the last evaluation.</param>
    /// <returns>The statuses.</returns>
    public IReadOnlyList<HealthLevel> Levels(IReadOnlySet<string> items, DateTimeOffset at) =>
        [.. _states.Where(p => p.Value.Known == at && items.Contains(p.Key.Item))
            .Select(p => new HealthLevel(p.Key.Item, p.Key.Metric, p.Value.Level, p.Value.Value, p.Value.ThresholdOfLevel, p.Value.Unit))
            .OrderBy(l => l.ItemId, StringComparer.Ordinal).ThenBy(l => l.Metric, StringComparer.Ordinal)];

    /// <summary>
    /// Continues from the status another node reported when this one takes over: a metric it still measures below that status
    /// (it started later, or samples another moment) recovers through the hysteresis instead of at once. A reported state has none.
    /// </summary>
    /// <param name="item">The item id.</param>
    /// <param name="metric">The metric key.</param>
    /// <param name="reported">The status the other node reported.</param>
    public void Adopt(string item, string metric, HealthStatus reported)
    {
        if (metric != StateMetric && _states.TryGetValue((item, metric), out var state) && reported.Rank() > state.Level.Rank())
        {
            state.Level = reported;
            state.RecoveringSince = null;
        }
    }

    private HealthStatus Advance(string item, MetricReading metric, ThresholdRule rule, decimal? warning, decimal? error, DateTimeOffset at, List<HealthTransition> transitions)
    {
        var key = (item, metric.Metric);
        var state = _states.TryGetValue(key, out var existing) ? existing : _states[key] = new MetricState();
        state.Measured(at, metric.Value, warning, error, metric.Unit);
        var value = metric.Value;
        var breachesError = rule.Breaches(value, error);
        var breachesWarning = breachesError || rule.Breaches(value, warning);
        state.ErrorSince = breachesError ? state.ErrorSince ?? at : null;
        state.WarningSince = breachesWarning ? state.WarningSince ?? at : null;

        var target = state.ErrorSince is { } e && at - e >= rule.Sustain ? HealthStatus.Error
            : state.WarningSince is { } w && at - w >= rule.Sustain ? HealthStatus.Warning
            : HealthStatus.Ok;
        if (target.Rank() > state.Level.Rank())
        {
            Move(state, item, metric, target, target == HealthStatus.Error ? error : warning, at, transitions);
            return state.Level;
        }

        if (target.Rank() < state.Level.Rank())
        {
            // Hysteresis: the level the value still holds once the 10 % recovery band is applied.
            var holds = rule.HoldsAgainstRecovery(value, error) ? HealthStatus.Error
                : rule.HoldsAgainstRecovery(value, warning) ? HealthStatus.Warning
                : HealthStatus.Ok;
            var next = holds.Rank() > target.Rank() ? holds : target;
            if (next.Rank() < state.Level.Rank())
            {
                state.RecoveringSince ??= at;
                if (at - state.RecoveringSince.Value >= ThresholdRule.RecoveryHold)
                {
                    Move(state, item, metric, next, next == HealthStatus.Warning ? warning : null, at, transitions);
                }

                return state.Level;
            }
        }

        state.RecoveringSince = null;
        return state.Level;
    }

    private HealthStatus Report(string item, HealthStatus reported, bool undecided, DateTimeOffset at, List<HealthTransition> transitions)
    {
        var key = (item, StateMetric);
        var state = _states.TryGetValue(key, out var existing) ? existing : _states[key] = new MetricState();
        state.Seen = at;

        // An unknown or undecided state changes nothing: the last known status stays the reference for the next transition.
        if (reported == HealthStatus.Unknown || undecided)
        {
            return reported;
        }

        state.Known = at;
        if (reported != state.Level)
        {
            transitions.Add(new HealthTransition(item, StateMetric, 0, state.Level, reported, null, null, at));
            state.Level = reported;
        }

        return reported;
    }

    private static void Move(MetricState state, string item, MetricReading metric, HealthStatus to, decimal? threshold, DateTimeOffset at, List<HealthTransition> transitions)
    {
        transitions.Add(new HealthTransition(item, metric.Metric, metric.Value, state.Level, to, threshold, metric.Unit, at));
        state.Level = to;
        state.RecoveringSince = null;
    }

    private void Forget(DateTimeOffset at)
    {
        foreach (var key in _states.Where(p => at - p.Value.Seen > _forgetAfter).Select(p => p.Key).ToList())
        {
            _states.Remove(key);
        }
    }

    private sealed class MetricState
    {
        public HealthStatus Level { get; set; } = HealthStatus.Ok;

        public DateTimeOffset? WarningSince { get; set; }

        public DateTimeOffset? ErrorSince { get; set; }

        public DateTimeOffset? RecoveringSince { get; set; }

        public DateTimeOffset Seen { get; set; }

        /// <summary>Gets or sets when it was last seen with a known value or state.</summary>
        public DateTimeOffset Known { get; set; }

        public decimal Value { get; private set; }

        public string? Unit { get; private set; }

        public decimal? ThresholdOfLevel => Level switch { HealthStatus.Error => _error, HealthStatus.Warning => _warning, _ => null };

        private decimal? _warning;
        private decimal? _error;

        public void Measured(DateTimeOffset at, decimal value, decimal? warning, decimal? error, string? unit)
        {
            Seen = at;
            Known = at;
            Value = value;
            Unit = unit;
            _warning = warning;
            _error = error;
        }
    }
}
