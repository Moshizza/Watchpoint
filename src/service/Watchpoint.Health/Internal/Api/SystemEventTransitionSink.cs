using Microsoft.Extensions.Logging;
using Watchpoint.Events.Contracts;
using Watchpoint.Health.Internal.Aggregation;
using Watchpoint.Health.Internal.Thresholds;

namespace Watchpoint.Health.Internal.Api;

/// <summary>
/// Raises <c>health.warning</c>, <c>health.error</c> and <c>health.recovered</c> system events of this node's items (spec HLT
/// §5), which alarms can watch. A transition happens once, so the events wait, in order, until the event log has them; they
/// are published beside the health loop (<see cref="EventPass"/>), each with the id it got when it was queued, so that an
/// append whose answer was lost does not store it twice. Site-wide items: <see cref="SiteHealthReporter"/>.
/// </summary>
internal sealed class SystemEventTransitionSink : IHealthTransitionSink, IDisposable
{
    /// <summary>How many events wait at most; beyond it the oldest is dropped and logged.</summary>
    public const int MaxPending = 1_000;

    private readonly Lock _gate = new();
    private readonly Queue<(Guid Id, HealthTransition Transition)> _pending = new();
    private readonly HealthEventPublisher _publisher;
    private readonly EventPass _pass;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;

    public SystemEventTransitionSink(ISystemEventPublisher events, ILogger<SystemEventTransitionSink> logger, TimeProvider? time = null)
    {
        _publisher = new HealthEventPublisher(events, logger);
        _pass = new EventPass(DrainAsync, logger);
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public ValueTask OnTransitionsAsync(IReadOnlyList<HealthTransition> transitions, CancellationToken ct)
    {
        lock (_gate)
        {
            foreach (var transition in transitions)
            {
                if (_pending.Count == MaxPending)
                {
                    var (_, dropped) = _pending.Dequeue();
                    HealthLog.EventFailed(_logger, dropped.EventKind, dropped.ItemId, null);
                }

                _pending.Enqueue((Guid.CreateVersion7(), transition));
            }
        }

        _pass.Start();
        return ValueTask.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        await _pass.StopAsync(_time, ct).ConfigureAwait(false);
        lock (_gate)
        {
            if (_pending.Count > 0)
            {
                HealthLog.EventsNotPublished(_logger, _pending.Count);
            }
        }
    }

    public void Dispose() => _pass.Dispose();

    private async Task<bool> DrainAsync(CancellationToken ct)
    {
        while (true)
        {
            (Guid Id, HealthTransition Transition) next;
            int waiting;
            lock (_gate)
            {
                if (!_pending.TryPeek(out next))
                {
                    return true;
                }

                waiting = _pending.Count;
            }

            if (!await _publisher.TryPublishAsync(next.Transition, next.Id, waiting, ct).ConfigureAwait(false))
            {
                return false;
            }

            lock (_gate)
            {
                // The limit may have dropped it while it was sent.
                if (_pending.TryPeek(out var head) && head.Id == next.Id)
                {
                    _pending.Dequeue();
                }
            }
        }
    }
}
