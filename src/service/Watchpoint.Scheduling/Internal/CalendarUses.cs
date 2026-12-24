using Microsoft.Extensions.Logging;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Scheduling.Contracts;
using Watchpoint.Scheduling.Internal.Configuration;

namespace Watchpoint.Scheduling.Internal;

/// <summary>
/// Who uses which calendar (spec SCH §7), and the guard between a deletion and a change that starts to use the calendar: both register here
/// under one lock, then a deletion looks at what is being saved and at what the modules report, a change at what is being deleted.
/// </summary>
/// <param name="calendars">The calendars in force.</param>
/// <param name="providers">The modules that store calendar keys; resolved at the first check, because they need this guard themselves.</param>
/// <param name="logger">The logger.</param>
internal sealed class CalendarUses(CalendarService calendars, Func<IEnumerable<ICalendarReferenceProvider>> providers, ILogger<CalendarUses> logger) : ICalendarUsage, ICalendarFaults
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _starting = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _going = new(StringComparer.Ordinal);
    private HashSet<CalendarReference> _reported = [];

    /// <inheritdoc />
    public bool Exists(string calendarKey, IReadOnlyCollection<DraftEntry> draft)
    {
        ArgumentNullException.ThrowIfNull(calendarKey);
        ArgumentNullException.ThrowIfNull(draft);
        var entries = draft.Where(e => e.Ref.Type == SchedulingDocuments.CalendarType).ToList();
        if (entries.Any(e => e.Operation != EntryOperation.Delete && SchedulingDocuments.KeyOf(e.Content) == calendarKey))
        {
            return true;
        }

        return calendars.Get(calendarKey).TryGetValue(out var live, out _) && entries.All(e => e.Ref.Id != live.Id.Value);
    }

    /// <inheritdoc />
    public Result<IDisposable> Begin(IEnumerable<string> calendarKeys, IReadOnlyCollection<DraftEntry> draft)
    {
        ArgumentNullException.ThrowIfNull(calendarKeys);
        var keys = calendarKeys.Distinct(StringComparer.Ordinal).ToList();
        lock (_gate)
        {
            if (keys.Find(k => _going.ContainsKey(k) || !Exists(k, draft)) is { } gone)
            {
                return SchedulingErrors.CalendarNotFound(gone);
            }

            return Hold(_starting, keys);
        }
    }

    /// <summary>
    /// Announces that calendars are being deleted or renamed: from now on nobody starts to use them. Keep the lease until the change is in
    /// force or given up.
    /// </summary>
    /// <param name="keys">The keys that go.</param>
    /// <param name="draft">The entries of the publish.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The lease, or <c>scheduling.calendar.in_use</c>.</returns>
    public async ValueTask<Result<IDisposable>> CloseAsync(IReadOnlyCollection<string> keys, IReadOnlyCollection<DraftEntry> draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count == 0)
        {
            return new Lease(() => { }, _gate);
        }

        Lease lease;
        lock (_gate)
        {
            if (keys.FirstOrDefault(_starting.ContainsKey) is { } starting)
            {
                return SchedulingErrors.CalendarInUse(starting, _starting[starting]);
            }

            lease = Hold(_going, [.. keys.Distinct(StringComparer.Ordinal)]);
        }

        var kept = false;
        try
        {
            foreach (var key in keys)
            {
                if ((await UsersAsync(key, draft, ct).ConfigureAwait(false)).Count(u => u.PersonalTo is null) is > 0 and var users)
                {
                    return SchedulingErrors.CalendarInUse(key, users);
                }
            }

            kept = true;
            return lease;
        }
        finally
        {
            if (!kept)
            {
                lease.Dispose();
            }
        }
    }

    /// <summary>The objects that use a calendar once a draft is published: those in force that the draft does not touch, and those of its documents.</summary>
    /// <param name="key">The calendar key.</param>
    /// <param name="draft">The entries of the draft.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The uses, by kind and name.</returns>
    public async ValueTask<IReadOnlyList<CalendarReference>> UsersAsync(string key, IReadOnlyCollection<DraftEntry> draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var touched = draft.Select(e => (e.Ref.Type, e.Ref.Id)).ToHashSet();
        List<CalendarReference> users = [];
        foreach (var provider in providers())
        {
            users.AddRange((await provider.GetReferencesAsync(ct).ConfigureAwait(false)).Where(r => r.Calendar == key && !touched.Contains((r.Kind, r.Id))));
            users.AddRange(draft.Where(e => e.Operation != EntryOperation.Delete).SelectMany(provider.ReferencesIn).Where(r => r.Calendar == key));
        }

        return Sorted(users);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<CalendarReference>> FindAsync(CancellationToken ct)
    {
        List<CalendarReference> faults = [];
        foreach (var provider in providers())
        {
            faults.AddRange((await provider.GetReferencesAsync(ct).ConfigureAwait(false)).Where(r => r.PersonalTo is null && !calendars.Get(r.Calendar).IsSuccess));
        }

        // Each fault is logged once, and again when it comes back.
        var before = Interlocked.Exchange(ref _reported, [.. faults]);
        foreach (var fault in faults.Where(f => !before.Contains(f)))
        {
            SchedulingLog.CalendarMissing(logger, fault.Kind, fault.Id, fault.Calendar);
        }

        return Sorted(faults);
    }

    /// <summary>
    /// Counts the holders of each key, so that a key stays held until the last of them lets go. Call it under the lock.
    /// </summary>
    private Lease Hold(Dictionary<string, int> held, List<string> keys)
    {
        foreach (var key in keys)
        {
            held[key] = held.GetValueOrDefault(key) + 1;
        }

        return new Lease(() =>
        {
            foreach (var key in keys)
            {
                if (--held[key] == 0)
                {
                    held.Remove(key);
                }
            }
        }, _gate);
    }

    private static List<CalendarReference> Sorted(IEnumerable<CalendarReference> references) =>
        [.. references.Distinct().OrderBy(r => r.Calendar, StringComparer.Ordinal).ThenBy(r => r.Kind, StringComparer.Ordinal).ThenBy(r => r.Name, StringComparer.Ordinal).ThenBy(r => r.Id)];

    private sealed class Lease(Action release, Lock gate) : IDisposable
    {
        private Action? _release = release;

        public void Dispose()
        {
            lock (gate)
            {
                _release?.Invoke();
                _release = null;
            }
        }
    }
}
