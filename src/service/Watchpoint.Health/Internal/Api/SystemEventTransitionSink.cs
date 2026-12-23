using Watchpoint.Events.Contracts;
using Watchpoint.Health.Internal.Aggregation;
using Watchpoint.Health.Internal.Thresholds;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Health.Internal.Api;

/// <summary>Raises <c>health.warning</c>, <c>health.error</c> and <c>health.recovered</c> system events (spec HLT §5), which alarms can watch.</summary>
internal sealed class SystemEventTransitionSink(ISystemEventPublisher events) : IHealthTransitionSink
{
    public async ValueTask OnTransitionsAsync(IReadOnlyList<HealthTransition> transitions, CancellationToken ct)
    {
        foreach (var t in transitions)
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

            await events.PublishAsync(t.EventKind, payload, null, RecordOrigin.System, ct).ConfigureAwait(false);
        }
    }
}
