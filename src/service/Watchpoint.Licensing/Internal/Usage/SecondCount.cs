using Watchpoint.Registry.Contracts;

namespace Watchpoint.Licensing.Internal.UsageCalculation;

/// <summary>
/// Counts the device units a second time (spec LIC §6), from the rows of the database and with a sum of its own: <see cref="UsageCalculator"/> counts
/// what the registry has in memory.
/// </summary>
internal sealed class SecondCount(IRegistryDeviceCounts devices, IDeviceLicenceClassResolver classes)
{
    public async Task<decimal> DeviceUnitsAsync(CancellationToken ct) =>
        (await devices.CountEnabledAsync(ct).ConfigureAwait(false)).Sum(t => classes.Resolve(t.Key) is { } licenceClass ? t.Value * Forecast.Weight(licenceClass) : 0m);
}
