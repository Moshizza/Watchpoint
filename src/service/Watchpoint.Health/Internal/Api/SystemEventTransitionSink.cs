using Microsoft.Extensions.Logging;
using Watchpoint.Events.Contracts;
using Watchpoint.Health.Internal.Aggregation;
using Watchpoint.Health.Internal.Thresholds;

namespace Watchpoint.Health.Internal.Api;

/// <summary>
/// Raises <c>health.warning</c>, <c>health.error</c> and <c>health.recovered</c> system events of this node's items (spec HLT
/// §5), which alarms can watch. A transition happens once, so while the event log is unavailable the events wait, in order,
/// for the next snapshot. Site-wide items: <see cref="SiteHealthReporter"/>.
/// </summary>
internal sealed class SystemEventTransitionSink(ISystemEventPublisher events, ILogger<SystemEventTransitionSink> logger) : IHealthTransitionSink
{
    /// <summary>How many events wait at most; beyond it the oldest is dropped and logged.</summary>
    public const int MaxPending = 1_000;

    private readonly Queue<HealthTransition> _pending = new();
    private readonly HealthEventPublisher _publisher = new(events, logger);

    public async ValueTask OnTransitionsAsync(IReadOnlyList<HealthTransition> transitions, CancellationToken ct)
    {
        foreach (var transition in transitions)
        {
            if (_pending.Count == MaxPending)
            {
                var dropped = _pending.Dequeue();
                HealthLog.EventFailed(logger, dropped.EventKind, dropped.ItemId, null);
            }

            _pending.Enqueue(transition);
        }

        while (_pending.TryPeek(out var next) && await _publisher.TryPublishAsync(next, null, _pending.Count, ct).ConfigureAwait(false))
        {
            _pending.Dequeue();
        }
    }
}
