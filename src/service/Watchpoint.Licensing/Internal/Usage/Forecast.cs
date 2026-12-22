using Watchpoint.Model.Documents;

namespace Watchpoint.Licensing.Internal.UsageCalculation;

/// <summary>
/// One pending device change in a configuration draft (spec LIC §6): a device being enabled/created counts its
/// type's weight in; a device being disabled/deleted counts its current weight out.
/// </summary>
/// <param name="LicenceClass">The device type's licence class.</param>
/// <param name="Change">Whether the device is being enabled/created (<see langword="true"/>) or disabled/deleted.</param>
internal readonly record struct DraftDeviceChange(LicenceClass LicenceClass, bool Change);

/// <summary>
/// Projects device-unit usage from a configuration draft's pending device changes (spec LIC §6): "publishing the
/// current draft adds 12.4 units → 503.4 / 500" in the UI panel.
/// </summary>
internal static class Forecast
{
    /// <summary>Returns the licence-class weight (full 1, light 0.1, free 0).</summary>
    /// <param name="licenceClass">The licence class.</param>
    /// <returns>The weight.</returns>
    public static decimal Weight(LicenceClass licenceClass) => licenceClass switch
    {
        LicenceClass.Full => 1m,
        LicenceClass.Light => 0.1m,
        _ => 0m,
    };

    /// <summary>
    /// Projects device units: <paramref name="currentUnits"/> plus the weight of devices being enabled/created,
    /// minus the weight of devices being disabled/deleted.
    /// </summary>
    /// <param name="currentUnits">The currently published device units.</param>
    /// <param name="draftChanges">The draft's pending device changes.</param>
    /// <returns>The projected device units.</returns>
    public static decimal ProjectDeviceUnits(decimal currentUnits, IEnumerable<DraftDeviceChange> draftChanges)
    {
        ArgumentNullException.ThrowIfNull(draftChanges);
        var projected = currentUnits;
        foreach (var change in draftChanges)
        {
            var weight = Weight(change.LicenceClass);
            projected += change.Change ? weight : -weight;
        }

        return projected;
    }
}
