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

    /// <summary>The key of the setting that stores the bands.</summary>
    public const string SettingKey = "priorityBands";

    /// <summary>The key of the setting that stores the version of the <c>alarms.settings</c> configuration document (CFG §4).</summary>
    public const string VersionKey = "priorityBands.version";

    private volatile IReadOnlyList<PriorityBand> _bands = Default;
    private long _version;

    /// <summary>Gets the version of the bands as a configuration document: 0 until changed, then one more at each change.</summary>
    public long Version => Interlocked.Read(ref _version);

    /// <summary>Sets the version (loaded at start, or after a change).</summary>
    /// <param name="version">The version.</param>
    public void SetVersion(long version) => Interlocked.Exchange(ref _version, version);

    /// <summary>Whether bands cover 1 to 1000 without gaps or overlaps, each with a name.</summary>
    /// <param name="bands">The bands.</param>
    /// <returns>The bands ordered by priority, or <see langword="null"/> when not valid.</returns>
    public static IReadOnlyList<PriorityBand>? Ordered(IReadOnlyList<PriorityBand> bands)
    {
        ArgumentNullException.ThrowIfNull(bands);
        var ordered = bands.OrderBy(b => b.Min).ToList();
        return ordered.Count == 0 || ordered[0].Min != 1 || ordered[^1].Max != 1000 || ordered.Any(b => b.Min > b.Max || string.IsNullOrWhiteSpace(b.Name))
            || ordered.Zip(ordered.Skip(1)).Any(p => p.Second.Min != p.First.Max + 1)
            ? null
            : ordered;
    }

    /// <summary>Loads the bands from their stored JSON; a document that is not valid is ignored.</summary>
    /// <param name="json">The JSON array of bands.</param>
    /// <returns><see langword="true"/> when loaded.</returns>
    public bool TryLoad(string json)
    {
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize(json, Lifecycle.AlarmJson.Info<List<PriorityBand>>()) is { } list && TryReplace(list);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>Reads the stored bands and their version; without any, those in force stay.</summary>
    /// <param name="store">The store.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public async Task LoadAsync(Contracts.IAlarmRuleStore store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        var json = await store.GetSettingAsync(SettingKey, ct).ConfigureAwait(false);
        var version = await store.GetSettingAsync(VersionKey, ct).ConfigureAwait(false);
        if (json is not null)
        {
            TryLoad(json);
        }

        if (long.TryParse(version, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number))
        {
            SetVersion(number);
        }
    }

    /// <summary>Gets the bands as the JSON that is stored.</summary>
    /// <returns>The JSON array.</returns>
    public string ToJson() => System.Text.Json.JsonSerializer.Serialize(_bands.ToList(), Lifecycle.AlarmJson.Info<List<PriorityBand>>());

    /// <summary>Gets the bands in force.</summary>
    public IReadOnlyList<PriorityBand> Bands => _bands;

    /// <summary>Replaces the bands.</summary>
    /// <param name="bands">The bands: they must cover 1 to 1000 without gaps or overlaps.</param>
    /// <returns><see langword="true"/> when accepted.</returns>
    public bool TryReplace(IReadOnlyList<PriorityBand> bands)
    {
        if (Ordered(bands) is not { } ordered)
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
