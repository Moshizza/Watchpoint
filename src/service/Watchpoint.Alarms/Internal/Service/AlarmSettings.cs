using System.Text.Json;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Storage;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Alarms.Internal.Service;

/// <summary>Changes the alarm settings of the site directly, without a publish (spec ALM §8).</summary>
/// <param name="bands">The bands in force.</param>
/// <param name="rules">The rules: a publish holds their gate while it changes the bands.</param>
/// <param name="writes">The direct writes.</param>
internal sealed class AlarmSettings(PriorityBands bands, AlarmRuleService rules, AlarmWrites writes)
{
    /// <summary>Replaces the priority bands, if they still have the version the change was made on.</summary>
    /// <param name="value">The bands: they must cover 1 to 1000 without gaps or overlaps.</param>
    /// <param name="expected">The version they must have (<c>If-Match</c>).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The bands in force with their version, a validation error or <c>common.version.conflict</c>.</returns>
    public Task<Result<(IReadOnlyList<PriorityBand> Bands, long Version)>> SaveBandsAsync(IReadOnlyList<PriorityBand>? value, long? expected, CancellationToken ct)
    {
        if (value is null || PriorityBands.Ordered(value) is not { } ordered)
        {
            return Task.FromResult<Result<(IReadOnlyList<PriorityBand>, long)>>(
                CommonErrors.ValidationFailed([FieldError.Create("/bands", CommonErrorCodes.ValueInvalidFormat, ("expected", "bands covering 1 to 1000"))]));
        }

        var json = JsonSerializer.Serialize(ordered.ToList(), AlarmJson.Info<List<PriorityBand>>());
        return writes.RunAsync<(IReadOnlyList<PriorityBand>, long)>(async (commit, token) =>
        {
            using var lease = await rules.LockAsync(token).ConfigureAwait(false);
            if (AlarmWrites.Stale(expected, bands.Version) is { } stale)
            {
                return stale;
            }

            var version = bands.Version + 1;
            await commit(AlarmConfigWrite.Nothing with { Bands = (json, version) }, token).ConfigureAwait(false);
            bands.TryReplace(ordered);
            bands.SetVersion(version);
            return (ordered, version);
        }, ct);
    }
}
