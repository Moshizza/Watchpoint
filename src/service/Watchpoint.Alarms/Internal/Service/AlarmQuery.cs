using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Alarms.Internal.Service;

/// <summary>In-memory queries over the alarms of every partition (spec ALM §8).</summary>
/// <param name="runtime">The alarms.</param>
/// <param name="facts">The registry facts of devices (location, category).</param>
/// <param name="bands">The priority bands.</param>
/// <param name="audience">The audience check (ALM §13); <see langword="null"/> shows every alarm in scope.</param>
internal sealed class AlarmQuery(AlarmRuntime runtime, IDeviceFactsSource facts, PriorityBands bands, Audience.AudienceResolver? audience = null) : IAlarmQuery
{
    /// <inheritdoc />
    public IReadOnlyList<Alarm> GetActive(AlarmFilter filter, IVisibleScope scope)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(scope);
        return [.. runtime.Partitions.SelectMany(p => p.All).Where(a => a.IsOpen && Matches(a, filter, scope)).OrderBy(a => a.Priority).ThenBy(a => a.RaisedAt)];
    }

    /// <inheritdoc />
    public Result<Alarm> Get(AlarmId id) =>
        runtime.Find(id) is { } alarm ? alarm : Error.NotFound(AlarmErrors.NotFound, ("id", id.ToString()));

    /// <inheritdoc />
    public AlarmCounters GetCounters(AlarmFilter filter, IVisibleScope scope)
    {
        var alarms = GetActive(filter, scope);
        var byBand = bands.Bands.ToDictionary(b => b.Name, _ => 0);
        foreach (var a in alarms)
        {
            byBand[bands.BandOf(a.Priority)]++;
        }

        return new AlarmCounters(
            alarms.Count,
            alarms.Count(a => a.State is AlarmState.Active or AlarmState.ActiveResolved),
            filter.ForUser is { } user ? alarms.Count(a => a.Owner?.User == user) : 0,
            byBand);
    }

    /// <summary>Whether an alarm matches a filter within a scope (used by the live topic too).</summary>
    /// <param name="a">The alarm.</param>
    /// <param name="f">The filter.</param>
    /// <param name="scope">The scope.</param>
    /// <returns><see langword="true"/> when it matches.</returns>
    public bool Matches(Alarm a, AlarmFilter f, IVisibleScope scope)
    {
        // The audience (ALM §13) applies to the alarms a user asks for (ForUser); internal callers pass no user.
        var viewer = f.ForUser is { } user && audience is not null ? audience.For(user) : null;
        if (!scope.IsEverything)
        {
            if (a.Source.Device is { } d ? scope.Devices?.Contains(d) != true : viewer?.SystemAlarms != true)
            {
                return false;
            }
        }

        if (viewer is not null && !Audience.AudienceResolver.Admits(viewer, f.Workstation, a))
        {
            return false;
        }

        if ((f.MinPriority is { } min && a.Priority < min) || (f.MaxPriority is { } max && a.Priority > max)
            || (f.States is { Count: > 0 } states && !states.Contains(a.State))
            || (f.Rules is { Count: > 0 } rules && !rules.Contains(a.RuleId))
            || (f.Unassigned == true && a.Owner is not null)
            || (f.Mine == true && (f.ForUser is not { } me || a.Owner?.User != me)))
        {
            return false;
        }

        if (f.LocationsSubtree is { Count: > 0 } || f.Categories is { Count: > 0 })
        {
            var device = a.Source.Device is { } id ? facts.Find(id) : null;
            if (device is null
                || (f.LocationsSubtree is { Count: > 0 } locations && !device.Locations.Any(locations.Contains))
                || (f.Categories is { Count: > 0 } categories && !categories.Contains(device.Category)))
            {
                return false;
            }
        }

        return true;
    }
}
