using System.Collections.Concurrent;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Internal.Audience;

/// <summary>The default directory: no groups, every priority, system alarms only with an unrestricted scope.</summary>
internal sealed class UnrestrictedViewerDirectory : IAlarmViewerDirectory
{
    /// <inheritdoc/>
    public AlarmViewer Viewer(UserId user) => AlarmViewer.Unrestricted;
}

/// <summary>
/// The audience check (spec ALM §13): an alarm is visible to a user iff the RGT scope includes its source (or, for a system alarm, the user
/// may see system alarms), its priority is within the user's <c>alarms.view</c> range, and its audience is empty or names one of the user's
/// groups or the session's workstation. Viewers are cached per user; the cache is invalidated on rights or group changes, and entries also
/// expire after <see cref="Lifetime"/> so a missed signal heals by itself.
/// </summary>
/// <param name="directory">The viewer directory.</param>
/// <param name="time">The clock.</param>
internal sealed class AudienceResolver(IAlarmViewerDirectory directory, TimeProvider time) : IAlarmAudienceCache
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<UserId, (AlarmViewer Viewer, DateTimeOffset Until)> _cache = new();

    /// <summary>Gets the (cached) viewer of a user.</summary>
    /// <param name="user">The user.</param>
    /// <returns>The viewer.</returns>
    public AlarmViewer For(UserId user)
    {
        var now = time.GetUtcNow();
        if (_cache.TryGetValue(user, out var entry) && entry.Until > now)
        {
            return entry.Viewer;
        }

        var viewer = directory.Viewer(user);
        _cache[user] = (viewer, now + Lifetime);
        return viewer;
    }

    /// <inheritdoc/>
    public void Invalidate(IReadOnlyCollection<UserId>? users)
    {
        if (users is null)
        {
            _cache.Clear();
            return;
        }

        foreach (var user in users)
        {
            _cache.TryRemove(user, out _);
        }
    }

    /// <summary>Whether the alarm's priority and audience admit the viewer (the scope is checked by the caller).</summary>
    /// <param name="viewer">The viewer.</param>
    /// <param name="workstation">The session's workstation.</param>
    /// <param name="alarm">The alarm.</param>
    /// <returns><see langword="true"/> when admitted.</returns>
    public static bool Admits(AlarmViewer viewer, WorkstationId? workstation, Alarm alarm)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        ArgumentNullException.ThrowIfNull(alarm);
        if (alarm.Priority < viewer.MinPriority || alarm.Priority > viewer.MaxPriority)
        {
            return false;
        }

        return Admits(viewer, workstation, alarm.Audience);
    }

    /// <summary>Whether an audience admits the viewer: it is empty, or names one of their groups or the session's workstation.</summary>
    /// <param name="viewer">The viewer.</param>
    /// <param name="workstation">The session's workstation.</param>
    /// <param name="audience">The audience.</param>
    /// <returns><see langword="true"/> when admitted.</returns>
    public static bool Admits(AlarmViewer viewer, WorkstationId? workstation, AlarmAudience audience)
    {
        if (audience.UserGroups.Count == 0 && audience.Workstations.Count == 0)
        {
            return true;
        }

        return audience.UserGroups.Any(viewer.Groups.Contains) || (workstation is { } w && audience.Workstations.Contains(w));
    }
}
