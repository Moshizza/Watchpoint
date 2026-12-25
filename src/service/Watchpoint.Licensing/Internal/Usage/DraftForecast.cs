using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Licensing.Internal.Enforcement;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Licensing.Internal.UsageCalculation;

/// <summary>What publishing a draft would do to the device units (spec LIC §11).</summary>
internal sealed record UnitsForecast(decimal Current, decimal Added, decimal Projected, decimal? Limit);

/// <summary>Compares the draft's devices with the published ones, by the weights the publish check uses.</summary>
internal sealed class DraftForecast(IRegistryReader registry, IDeviceLicenceClassResolver classes, UsageCalculator usage, LicenceValidator validator)
{
    public async Task<UnitsForecast> ComputeAsync(IReadOnlyList<DraftEntry> entries, CancellationToken ct)
    {
        var added = 0m;
        foreach (var entry in entries.Where(e => e.Ref.Type == PublishGuard.Device))
        {
            var before = entry.Operation != EntryOperation.Create
                && registry.GetDevice(DeviceId.From(entry.Ref.Id)).TryGetValue(out var device, out _) && device.Enabled
                    ? Forecast.Weight(classes.Resolve(device.Type) ?? Model.Documents.LicenceClass.Free) : 0m;
            var after = entry.Operation == EntryOperation.Delete ? 0m : PublishGuard.Units(entry.Content, classes);
            added += after - before;
        }

        var current = (await usage.ComputeAsync(ct).ConfigureAwait(false)).DeviceUnits;
        return new UnitsForecast(current, added, current + added, validator.CachedQuotas?.DeviceUnits);
    }
}
