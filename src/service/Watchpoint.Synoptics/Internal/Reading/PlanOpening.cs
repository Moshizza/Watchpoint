using Watchpoint.Kernel.Ids;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Synoptics.Internal.Reading;

/// <summary>Who may open a plan (spec SYN §5.2).</summary>
internal sealed class PlanOpening(IRegistryReader registry)
{
    /// <summary>Someone who sees at least one device bound on it, or the whole of its location (the whole site for none).</summary>
    public bool Opens(PlanSummary plan, ISight sight) =>
        plan.Devices.Any(d => registry.GetDevice(DeviceId.From(d)).IsSuccess && sight.Sees(DeviceId.From(d))) || Covers(plan, sight);

    public static bool Covers(PlanSummary plan, ISight sight) => sight.Covers(plan.Location is { } at ? LocationId.From(at) : null);
}
