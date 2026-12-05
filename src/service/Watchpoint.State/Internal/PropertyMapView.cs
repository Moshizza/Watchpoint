using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.State.Internal;

/// <summary>Adapts a property map to the view MOD's state summary evaluator reads (spec STA §6.1).</summary>
internal sealed class PropertyMapView(IReadOnlyDictionary<PropertyPath, PropertyState> properties) : IDeviceStateView
{
    public bool TryGet(PropertyPath path, out PropertyValueView value)
    {
        if (properties.TryGetValue(path, out var state))
        {
            value = new PropertyValueView(state.Value, state.Quality);
            return true;
        }

        value = default;
        return false;
    }
}

/// <summary>
/// The same view, but every property reports quality <see cref="Quality.Stale"/> regardless of its stored quality
/// (spec STA §4: "if <c>ServerUnavailable</c> is true, every property is reported with quality <c>Stale</c> (stored
/// quality unchanged)"). Used to recompute a device's summary while its hosting server is unavailable, so the
/// evaluator reaches the same <c>Unknown</c>/stale-driven result a reader sees (<c>DeviceStateJson</c> applies the
/// identical override for API responses).
/// </summary>
internal sealed class EffectiveQualityView(IReadOnlyDictionary<PropertyPath, PropertyState> properties) : IDeviceStateView
{
    public bool TryGet(PropertyPath path, out PropertyValueView value)
    {
        if (properties.TryGetValue(path, out var state))
        {
            value = new PropertyValueView(state.Value, Quality.Stale);
            return true;
        }

        value = default;
        return false;
    }
}
