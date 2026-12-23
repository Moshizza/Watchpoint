using Microsoft.Extensions.Logging;
using Watchpoint.Events.Contracts;
using Watchpoint.Health.Internal.Aggregation;
using Watchpoint.Health.Internal.Thresholds;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Health.Internal.Api;

/// <summary>
/// Raises <c>health.warning</c>, <c>health.error</c> and <c>health.recovered</c> system events (spec HLT §5), which alarms
/// can watch. A transition happens once, so while the event log is unavailable the events wait, in order, for the next snapshot.
/// </summary>
internal sealed class SystemEventTransitionSink(ISystemEventPublisher events, ILogger<SystemEventTransitionSink> logger) : IHealthTransitionSink
{
    /// <summary>How many events wait at most; beyond it the oldest is dropped and logged.</summary>
    public const int MaxPending = 1_000;

    private readonly Queue<HealthTransition> _pending = new();
    private bool _unavailable;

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

        while (_pending.TryPeek(out var next))
        {
            try
            {
                await events.PublishAsync(next.EventKind, Payload(next), null, RecordOrigin.System, ct).ConfigureAwait(false);
                _unavailable = false;
            }
            catch (PipelineException e) when (e.Error.Kind == ErrorKind.Unavailable)
            {
                // Each attempt waits for the log's append timeout: one per snapshot, logged once per outage.
                if (!_unavailable)
                {
                    _unavailable = true;
                    HealthLog.EventsWaiting(logger, _pending.Count, e);
                }

                return;
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                HealthLog.EventFailed(logger, next.EventKind, next.ItemId, e);
            }

            _pending.Dequeue();
        }
    }

    private static Dictionary<string, WpValue> Payload(HealthTransition t)
    {
        var payload = new Dictionary<string, WpValue>(StringComparer.Ordinal)
        {
            ["item"] = WpValue.String(t.ItemId),
            ["metric"] = WpValue.String(t.Metric),
            ["value"] = WpValue.Decimal(t.Value),
            ["from"] = WpValue.String(t.From.ToString().ToLowerInvariant()),
            ["to"] = WpValue.String(t.To.ToString().ToLowerInvariant()),
        };
        if (t.Threshold is { } threshold)
        {
            payload["threshold"] = WpValue.Decimal(threshold);
        }

        if (t.Unit is { } unit)
        {
            payload["unit"] = WpValue.String(unit);
        }

        return payload;
    }
}
