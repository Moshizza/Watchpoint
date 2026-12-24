using Watchpoint.Kernel.Ids;

namespace Watchpoint.Rights.Internal.Evaluation;

/// <summary>
/// The rights that begin or end with time (spec RGT §6): a grant schedule or a user's validity changes no data, so the next
/// such moment is computed and awaited, and the users whose rights differ then go the way of <c>rights.changed</c>. Each node
/// watches for its own connections.
/// </summary>
internal sealed partial class RightsEvaluator
{
    /// <summary>The users told in one call: a shift change of many users does not open all their lists in the same instant.</summary>
    internal const int NotifyBatch = 50;

    internal static readonly TimeSpan NotifyPause = TimeSpan.FromMilliseconds(100);

    /// <summary>The longest sleep: a wall clock that is set forward does not move the timer.</summary>
    private static readonly TimeSpan LongestSleep = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan ShortestSleep = TimeSpan.FromMilliseconds(10);

    private readonly object _scheduleGate = new();

    /// <summary>What is in force for each user whose rights depend on the time, as last told.</summary>
    private readonly Dictionary<UserId, string> _inForce = [];

    /// <summary>The next transition of each calendar in use.</summary>
    private readonly Dictionary<string, DateTimeOffset> _transitions = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _scheduleStop = new();
    private ITimer? _scheduleTimer;
    private DateTimeOffset _due = DateTimeOffset.MaxValue;
    private DateTimeOffset _looked;

    /// <summary>Starts watching the clock; the host calls it once the grants are loaded.</summary>
    public void WatchSchedules()
    {
        lock (_scheduleGate)
        {
            _scheduleTimer ??= _time.CreateTimer(_ => OnScheduleTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        RereadSchedules(null);
    }

    private void StopScheduleWatch()
    {
        lock (_scheduleGate)
        {
            _scheduleStop.Cancel();
            _scheduleTimer?.Dispose();
            _scheduleTimer = null;
        }
    }

    /// <summary>
    /// Takes what is in force now as the new starting point of <paramref name="users"/> (<see langword="null"/>: of everyone,
    /// after a calendar change). Telling them is left to the change that brought us here.
    /// </summary>
    private void RereadSchedules(IReadOnlyCollection<UserId>? users)
    {
        lock (_scheduleGate)
        {
            if (_scheduleTimer is null)
            {
                return;
            }

            var now = _time.GetUtcNow();
            if (users is null)
            {
                _transitions.Clear();
                _inForce.Clear();
            }

            var calendars = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var user in users ?? _grants.GetUsers())
            {
                if (InForce(user, now, calendars) is { } inForce)
                {
                    _inForce[user] = inForce;
                }
                else
                {
                    _inForce.Remove(user);
                }
            }

            Arm(now);
        }
    }

    private void OnScheduleTimer()
    {
        List<UserId> changed = [];
        try
        {
            lock (_scheduleGate)
            {
                if (_scheduleTimer is null)
                {
                    return;
                }

                var now = _time.GetUtcNow();

                // A clock set back crosses transitions the other way.
                if (now >= _due || now < _looked)
                {
                    if (now < _looked)
                    {
                        _transitions.Clear();
                    }

                    var calendars = new Dictionary<string, bool>(StringComparer.Ordinal);
                    foreach (var (user, before) in _inForce.ToArray())
                    {
                        var after = InForce(user, now, calendars) ?? string.Empty;
                        if (!string.Equals(before, after, StringComparison.Ordinal))
                        {
                            _inForce[user] = after;
                            changed.Add(user);
                        }
                    }
                }

                Arm(now);
            }
        }
#pragma warning disable CA1031 // A failed look is made again: an exception on a timer thread would end the process.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            RightsLog.ScheduleWatchFailed(_logger, ex);
            lock (_scheduleGate)
            {
                _scheduleTimer?.Change(LongestSleep, Timeout.InfiniteTimeSpan);
            }
        }

        if (changed.Count > 0)
        {
            RightsLog.RightsChanged(_logger, changed.Count, _version);
            _ = NotifyAsync(changed);
        }
    }

    private async Task NotifyAsync(List<UserId> users)
    {
        try
        {
            var first = true;
            foreach (var batch in users.Chunk(NotifyBatch))
            {
                if (!first)
                {
                    await Task.Delay(NotifyPause, _time, _scheduleStop.Token).ConfigureAwait(false);
                }

                first = false;
                _sink?.RightsChanged(batch);
            }
        }
        catch (OperationCanceledException)
        {
            // Disposed.
        }
#pragma warning disable CA1031 // A sink that fails must not fault an unobserved task.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            RightsLog.ScheduleWatchFailed(_logger, ex);
        }
    }

    /// <summary>The grants that apply to a user at an instant, whatever their schedule; <see langword="null"/> when time changes nothing for them.</summary>
    private string? InForce(UserId user, DateTimeOffset now, Dictionary<string, bool> calendars)
    {
        var u = _users.Find(user);
        var grants = _grants.GetGrants(user);
        if (u is null || u.Administrator || grants.Count == 0
            || (u.ValidFrom is null && u.ValidUntil is null && grants.All(g => g.ScheduleCalendar is null)))
        {
            return null;
        }

        if (!u.CanHoldRights(now))
        {
            return string.Empty;
        }

        bool Active(string calendar) => calendars.TryGetValue(calendar, out var known) ? known : calendars[calendar] = _calendars.IsActive(calendar, now);

        return string.Join('~', grants.Where(g => g.ScheduleCalendar is not { } cal || Active(cal))
            .Select(g => GrantIdentity.Canonical(g with { ScheduleCalendar = null })).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
    }

    /// <summary>Sets the timer to the next moment at which something may differ; called under <see cref="_scheduleGate"/>.</summary>
    private void Arm(DateTimeOffset now)
    {
        var due = DateTimeOffset.MaxValue;
        foreach (var user in _inForce.Keys)
        {
            var u = _users.Find(user);
            foreach (var bound in new[] { u?.ValidFrom, u?.ValidUntil })
            {
                if (bound > now && bound < due)
                {
                    due = bound.Value;
                }
            }

            foreach (var grant in _grants.GetGrants(user))
            {
                if (grant.ScheduleCalendar is not { } cal)
                {
                    continue;
                }

                if (!_transitions.TryGetValue(cal, out var next) || next <= now)
                {
                    // A calendar with no transition in sight is asked again the next day.
                    next = _transitions[cal] = _calendars.NextTransition(cal, now) ?? now.AddDays(1);
                }

                if (next < due)
                {
                    due = next;
                }
            }
        }

        _due = due;
        _looked = now;
        var sleep = due - now;
        _scheduleTimer!.Change(sleep > LongestSleep ? LongestSleep : sleep < ShortestSleep ? ShortestSleep : sleep, Timeout.InfiniteTimeSpan);
    }
}
