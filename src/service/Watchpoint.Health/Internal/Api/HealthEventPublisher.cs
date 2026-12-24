using Microsoft.Extensions.Logging;
using Watchpoint.Events.Contracts;
using Watchpoint.Health.Internal.Thresholds;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Health.Internal.Api;

/// <summary>Publishes a status transition as system event (spec HLT §5).</summary>
internal sealed class HealthEventPublisher(ISystemEventPublisher events, ILogger logger)
{
    private bool _unavailable;

    /// <summary>Publishes a transition; one that the publisher refuses is logged and counts as done.</summary>
    /// <param name="transition">The transition.</param>
    /// <param name="id">The record id, or null for a new one.</param>
    /// <param name="waiting">How many events wait, for the log.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns><see langword="false"/> when the event log is unavailable: try again later.</returns>
    public async ValueTask<bool> TryPublishAsync(HealthTransition transition, Guid? id, int waiting, CancellationToken ct)
    {
        try
        {
            var payload = Payload(transition);
            await events.PublishAsync(id ?? Guid.CreateVersion7(), transition.EventKind, payload, null, RecordOrigin.System, ct).ConfigureAwait(false);
            _unavailable = false;
        }
        catch (PipelineException e) when (e.Error.Kind == ErrorKind.Unavailable)
        {
            // Each attempt waits for the log's append timeout: one per snapshot, logged once per outage.
            if (!_unavailable)
            {
                _unavailable = true;
                HealthLog.EventsWaiting(logger, waiting, e);
            }

            return false;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            HealthLog.EventFailed(logger, transition.EventKind, transition.ItemId, e);
        }

        return true;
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
