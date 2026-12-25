using Watchpoint.Reports.Contracts;

namespace Watchpoint.Reports.Internal.Schedules;

/// <summary>The schedules as triggers of SCH, which fires them on one node of a cluster (spec SCH §5).</summary>
internal sealed class ScheduleTriggers(ScheduleStore store, ScheduleService schedules, IScheduleTriggers triggers) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, (ScheduleTrigger Trigger, string TimeZone, DateTimeOffset ArmedAt, IDisposable Registration)> _registered = [];

    public void Dispose() => _gate.Dispose();

    /// <summary>Registers the schedules that are new or changed and drops those that are gone or off: another node may have done that.</summary>
    public async Task RegisterAsync(CancellationToken ct)
    {
        schedules.Changed ??= RegisterAsync;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var due = (await store.ListAsync(null, ct).ConfigureAwait(false)).Where(s => s.Enabled).ToDictionary(s => s.Id);
            foreach (var gone in _registered.Keys.Where(id => !due.ContainsKey(id)).ToList())
            {
                _registered.Remove(gone, out var old);
                old.Registration.Dispose();
            }

            foreach (var (id, schedule) in due)
            {
                var (trigger, zone) = (schedule.Document.Trigger, schedule.Document.TimeZone);
                if (_registered.TryGetValue(id, out var known) && known.Trigger == trigger && known.TimeZone == zone && known.ArmedAt == schedule.ArmedAt)
                {
                    continue;
                }

                // The same key: the new registration replaces the one before.
                _registered[id] = (trigger, zone, schedule.ArmedAt, triggers.Register(id.ToString("N"), trigger, zone,
                    async (fired, stop) => await schedules.DueAsync(id, fired, stop).ConfigureAwait(false)));
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
