namespace Watchpoint.Alarms.Internal.Service;

/// <summary>One priority band: a name and the priorities it covers (spec ALM §4.5; a lower number is more urgent).</summary>
/// <param name="Name">The band name.</param>
/// <param name="Min">The lowest priority number of the band.</param>
/// <param name="Max">The highest priority number of the band.</param>
internal sealed record PriorityBand(string Name, int Min, int Max);

/// <summary>The priority bands of the site (<c>wp_alarms.settings</c>); the defaults until the site changes them.</summary>
internal sealed class PriorityBands
{
    /// <summary>The default bands.</summary>
    public static IReadOnlyList<PriorityBand> Default { get; } =
    [
        new("critical", 1, 99), new("high", 100, 299), new("medium", 300, 599), new("low", 600, 899), new("info", 900, 1000),
    ];

    private volatile IReadOnlyList<PriorityBand> _bands = Default;

    /// <summary>Gets the bands in force.</summary>
    public IReadOnlyList<PriorityBand> Bands => _bands;

    /// <summary>Replaces the bands.</summary>
    /// <param name="bands">The bands: they must cover 1 to 1000 without gaps or overlaps.</param>
    /// <returns><see langword="true"/> when accepted.</returns>
    public bool TryReplace(IReadOnlyList<PriorityBand> bands)
    {
        ArgumentNullException.ThrowIfNull(bands);
        var ordered = bands.OrderBy(b => b.Min).ToList();
        if (ordered.Count == 0 || ordered[0].Min != 1 || ordered[^1].Max != 1000 || ordered.Any(b => b.Min > b.Max || string.IsNullOrWhiteSpace(b.Name))
            || ordered.Zip(ordered.Skip(1)).Any(p => p.Second.Min != p.First.Max + 1))
        {
            return false;
        }

        _bands = ordered;
        return true;
    }

    /// <summary>Gets the band of a priority.</summary>
    /// <param name="priority">The priority.</param>
    /// <returns>The band name.</returns>
    public string BandOf(int priority) => (_bands.FirstOrDefault(b => priority >= b.Min && priority <= b.Max) ?? _bands[^1]).Name;
}
