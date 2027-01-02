using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Licensing.Internal.UsageCalculation;

/// <summary>
/// Computes current usage against the licence's quotas (spec LIC §6), recomputed on REG/IDN/IRT change events,
/// debounced 5 seconds (<see cref="ScheduleRecompute"/>).
/// </summary>
internal sealed class UsageCalculator : IDisposable
{
    /// <summary>The 30-day named-user window (spec LIC §6).</summary>
    public static readonly TimeSpan MobileUserWindow = TimeSpan.FromDays(30);

    /// <summary>The debounce delay after a REG/IDN/IRT change event (spec LIC §6).</summary>
    public static readonly TimeSpan RecomputeDebounce = TimeSpan.FromSeconds(5);

    // The nodes of a cluster see the same time a moment apart.
    private static readonly TimeSpan _apart = TimeSpan.FromHours(1);

    private readonly IClusterMembership? _cluster;
    private readonly IUserDirectory? _users;
    private readonly LicenceRecords? _records;
    private readonly IRegistryReader _registry;
    private readonly IDeviceLicenceClassResolver _licenceClassResolver;
    private readonly ISessionRegistry _sessions;
    private readonly IMobileUserSightings _mobileSightings;
    private readonly IRemoteHostsSource _remoteHosts;
    private readonly IFeatureUsageSource _featureUsage;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _computing = new(1, 1);
    private readonly ITimer _debounceTimer;
    private bool _disposed;

    /// <summary>Creates the calculator.</summary>
    /// <param name="registry">Read-only registry query interface, for device units.</param>
    /// <param name="licenceClassResolver">Resolves a device's licence class weight.</param>
    /// <param name="sessions">Active session registry, for desktop/web seats and mobile sightings.</param>
    /// <param name="mobileSightings">The 30-day mobile named-user tracker.</param>
    /// <param name="remoteHosts">Enabled remote host count.</param>
    /// <param name="featureUsage">Feature/option keys currently in use.</param>
    /// <param name="time">Time provider (UTC "now" and the debounce timer).</param>
    /// <param name="logger">Logger of a failed recompute.</param>
    /// <param name="cluster">The members of the cluster, which count as nodes; one without it.</param>
    /// <param name="users">The users: one that is switched off or deleted is no mobile user any more.</param>
    /// <param name="records">The time of the licence, which a wrong clock does not change; the system clock without it.</param>
    public UsageCalculator(
        IRegistryReader registry,
        IDeviceLicenceClassResolver licenceClassResolver,
        ISessionRegistry sessions,
        IMobileUserSightings mobileSightings,
        IRemoteHostsSource remoteHosts,
        IFeatureUsageSource featureUsage,
        TimeProvider time,
        ILogger<UsageCalculator>? logger = null,
        IClusterMembership? cluster = null,
        IUserDirectory? users = null,
        LicenceRecords? records = null)
    {
        _users = users;
        _records = records;
        _cluster = cluster;
        _logger = logger ?? NullLogger<UsageCalculator>.Instance;
        _registry = registry;
        _licenceClassResolver = licenceClassResolver;
        _sessions = sessions;
        _mobileSightings = mobileSightings;
        _remoteHosts = remoteHosts;
        _featureUsage = featureUsage;
        _time = time;
        _debounceTimer = time.CreateTimer(_ => OnDebounceElapsed(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _registry.Changed += OnRegistryChanged;
    }

    /// <summary>Gets whether scripts ran on this node at the last computation; <see langword="null"/> when it cannot say.</summary>
    public bool? ScriptsRun { get; private set; }

    /// <summary>Raised once, after <see cref="RecomputeDebounce"/> of quiet following one or more <see cref="ScheduleRecompute"/> calls.</summary>
    public event Action<Usage>? Recomputed;

    /// <summary>Computes the current usage snapshot (spec LIC §6's counting rules); one computation runs at a time.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The usage snapshot.</returns>
    public async Task<Usage> ComputeAsync(CancellationToken ct)
    {
        await _computing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ComputeCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _computing.Release();
        }
    }

    private async Task<Usage> ComputeCoreAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var (deviceUnits, byClass, byCategory) = ComputeDeviceUnits();
        var active = _sessions.ListActive(new SessionQuery());
        var desktopSeats = active.Where(s => s.ClientKind == ClientKind.Desktop).Select(s => s.ClientInstanceId).Distinct(StringComparer.Ordinal).Count();
        var webSeats = active.Where(s => s.ClientKind == ClientKind.Web).Select(s => s.ClientInstanceId).Distinct(StringComparer.Ordinal).Count();
        var seen = SeenAt();
        await _mobileSightings.CorrectAsync(seen + _apart, ct).ConfigureAwait(false);
        foreach (var user in active.Where(s => s.ClientKind == ClientKind.Mobile).Select(s => s.UserId).Distinct())
        {
            await _mobileSightings.RecordSeenAsync(user, seen, ct).ConfigureAwait(false);
        }

        var mobileUsers = (await MobileUsersAsync(ct).ConfigureAwait(false)).Count;
        var features = await _featureUsage.LookAsync(ct).ConfigureAwait(false);
        ScriptsRun = features.ScriptsRun;
        return new Usage(deviceUnits, desktopSeats, webSeats, mobileUsers, Nodes: Math.Max(1, _cluster?.Members.Count(m => m.State != NodeState.Left) ?? 1), _remoteHosts.CountEnabled(), features.Keys, now)
        {
            FeaturesKnown = features.Known,
            UnitsByClass = byClass,
            UnitsByCategory = byCategory,
        };
    }

    /// <summary>The mobile users of now: everybody seen in the last 30 days, or signed in, whose account is in use (spec LIC §6).</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The users.</returns>
    public async Task<IReadOnlySet<UserId>> MobileUsersAsync(CancellationToken ct)
    {
        var users = (await _mobileSightings.SeenSinceAsync(SeenAt() - MobileUserWindow, ct).ConfigureAwait(false)).Select(id => UserId.From(id)).ToHashSet();
        users.UnionWith(_sessions.ListActive(new SessionQuery(ClientKind: ClientKind.Mobile)).Where(s => s.ClientKind == ClientKind.Mobile).Select(s => s.UserId));
        users.RemoveWhere(id => Find(id) is { Known: true, User: not { Enabled: true } });
        return users;
    }

    /// <summary>
    /// The seats that are held against the limit: what the sign-in allows on purpose is no overuse, neither the break-glass account nor the one seat more of an
    /// administrator (spec LIC §10).
    /// </summary>
    /// <param name="kind">The client kind.</param>
    /// <param name="limit">The limit.</param>
    /// <returns>The seats.</returns>
    public int SeatsHeldAgainst(ClientKind kind, int? limit)
    {
        var seats = _sessions.ListActive(new SessionQuery(ClientKind: kind)).Where(s => s.ClientKind == kind).GroupBy(s => s.ClientInstanceId, StringComparer.Ordinal)
            .Select(g => g.Select(s => Find(s.UserId).User).ToList())
            .Where(users => users.Any(u => u?.Kind != UserKind.BreakGlass)).ToList();
        return seats.Count > limit && seats.Any(users => users.Any(u => u is { Administrator: true })) ? seats.Count - 1 : seats.Count;
    }

    // Before the users are loaded nothing is known of any.
    private (bool Known, User? User) Find(UserId id)
    {
        try
        {
            return _users is null ? (false, null) : (true, _users.Get(id).TryGetValue(out var user, out _) ? user : null);
        }
        catch (InvalidOperationException)
        {
            return (false, null);
        }
    }

    private DateTimeOffset SeenAt() => _records?.Clock.Now ?? _time.GetUtcNow();

    /// <summary>
    /// Schedules a recompute after <see cref="RecomputeDebounce"/> of quiet; repeated calls within the window
    /// restart the timer, so <see cref="Recomputed"/> fires once per burst of changes.
    /// </summary>
    public void ScheduleRecompute()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _debounceTimer.Change(RecomputeDebounce, Timeout.InfiniteTimeSpan);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }

        _registry.Changed -= OnRegistryChanged;
        _debounceTimer.Dispose();
    }

    private void OnRegistryChanged(object? sender, Watchpoint.Registry.Contracts.RegistryChangedEventArgs e) => ScheduleRecompute();

    // Both lists and the total come from one pass, so that they always add up.
    private (decimal Total, List<UnitShare> ByClass, List<UnitShare> ByCategory) ComputeDeviceUnits()
    {
        var classes = new Dictionary<string, UnitShare>(StringComparer.Ordinal);
        var categories = new Dictionary<string, UnitShare>(StringComparer.Ordinal);
        decimal total = 0;
        string? cursor = null;
        do
        {
            var page = _registry.QueryDevices(new DeviceQuery(Enabled: true, Orphaned: false), new PageRequest(PageRequest.MaxLimit, cursor));
            foreach (var type in page.Items.GroupBy(d => d.Type))
            {
                var licenceClass = _licenceClassResolver.Resolve(type.Key) ?? Watchpoint.Model.Documents.LicenceClass.Free;
                var devices = type.Count();
                var units = devices * Forecast.Weight(licenceClass);
                total += units;
                Add(classes, licenceClass.ToString(), devices, units);
                Add(categories, _licenceClassResolver.CategoryOf(type.Key)?.ToString() ?? "unknown", devices, units);
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return (total, Ordered(classes), Ordered(categories));

        static void Add(Dictionary<string, UnitShare> shares, string name, int devices, decimal units)
        {
            var key = JsonNamingPolicy.CamelCase.ConvertName(name);
            var before = shares.GetValueOrDefault(key);
            shares[key] = new UnitShare(key, (before?.Devices ?? 0) + devices, (before?.Units ?? 0) + units);
        }

        static List<UnitShare> Ordered(Dictionary<string, UnitShare> shares) =>
            [.. shares.Values.OrderByDescending(s => s.Units).ThenByDescending(s => s.Devices).ThenBy(s => s.Name, StringComparer.Ordinal)];
    }

    // ScheduleRecompute's timer callback recomputes and raises Recomputed; wired here so ComputeAsync (above) stays pure and testable on its own.
    // A failure is logged: thrown in the timer callback it would end the process; the next change or validation computes again.
    private void OnDebounceElapsed() => _ = RecomputeAsync();

    private async Task RecomputeAsync()
    {
        try
        {
            var usage = await ComputeAsync(CancellationToken.None).ConfigureAwait(false);
            Recomputed?.Invoke(usage);
        }
        catch (Exception ex)
        {
            LicensingLog.UsageRecomputeFailed(_logger, ex);
        }
    }
}
