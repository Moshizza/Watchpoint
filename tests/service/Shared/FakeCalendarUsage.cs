using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Scheduling.Contracts;

namespace Watchpoint.Testing.Scheduling;

/// <summary>The calendars that exist, and who is saving a use of them.</summary>
internal sealed class FakeCalendarUsage(params string[] calendars) : ICalendarUsage
{
    public HashSet<string> Calendars { get; } = [.. calendars];

    public List<string> Begun { get; } = [];

    public int Open { get; private set; }

    public bool Exists(string calendarKey, IReadOnlyCollection<DraftEntry> draft) => Calendars.Contains(calendarKey);

    public Result<IDisposable> Begin(IEnumerable<string> calendarKeys, IReadOnlyCollection<DraftEntry> draft)
    {
        var keys = calendarKeys.ToList();
        if (keys.Find(k => !Calendars.Contains(k)) is { } gone)
        {
            return Error.NotFound("scheduling.calendar.not_found", ("calendar", gone));
        }

        Begun.AddRange(keys);
        Open++;
        return new Lease(this);
    }

    private sealed class Lease(FakeCalendarUsage usage) : IDisposable
    {
        public void Dispose() => usage.Open--;
    }
}

/// <summary>A draft without entries over a configuration without objects.</summary>
internal sealed class EmptyDraft : IDraftView
{
    public ValueTask<DraftObjectState> GetAsync(ConfigObjectRef reference, CancellationToken ct) => ValueTask.FromResult(new DraftObjectState(DraftObjectSource.Missing, null, null));
}
