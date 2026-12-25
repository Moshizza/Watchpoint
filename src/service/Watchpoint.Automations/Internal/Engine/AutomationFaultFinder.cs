using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Compile;
using Watchpoint.Automations.Internal.Triggers;

namespace Watchpoint.Automations.Internal.Engine;

/// <summary>Looks for published automations that do not do what they should.</summary>
/// <param name="catalog">The automations.</param>
/// <param name="identities">What their identities may do.</param>
/// <param name="time">The clock.</param>
internal sealed class AutomationFaultFinder(AutomationCatalog catalog, IdentityCheck identities, TimeProvider time) : IAutomationFaults
{
    /// <inheritdoc />
    public AutomationFaults Find()
    {
        var now = time.GetUtcNow();
        var on = catalog.All.Values.Where(a => a.Compiled?.Automation.Enabled != false).ToList();
        var fit = on.Where(a => a.Compiled is { } c && identities.Unusable(c.Automation.Identity, now) is null).Select(a => a.Compiled!.Automation).ToList();
        return new AutomationFaults(on.Count - fit.Count, fit.Count(a => a.Safety && !identities.GoesFirst(a)));
    }
}
