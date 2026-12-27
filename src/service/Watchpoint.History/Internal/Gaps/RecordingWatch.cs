using Microsoft.Extensions.Logging;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Paging;
using Watchpoint.Registry.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Gaps;

/// <summary>
/// Runs beside the consumer of property values, on the node that reads it (spec HIS §5.1): says every <see cref="HistorySettings.RecordedInterval"/>
/// up to when history has recorded, so that the time in which no node ran is found after a crash, and records which devices are disabled.
/// </summary>
internal sealed class RecordingWatch(IHistoryStore store, GapRecorder gaps, HistorySettings settings, TimeProvider time, ILogger<RecordingWatch> logger, IRegistryReader? registry = null)
{
    private const int DisabledPage = 1_000;

    /// <summary>How long the next batch of a backlog may take to come.</summary>
    private static readonly TimeSpan _next = TimeSpan.FromSeconds(10);

    private readonly DateTimeOffset _runningSince = time.GetUtcNow();
    private readonly Lock _gate = new();
    private DateTimeOffset? _writing;
    private (DateTimeOffset Last, DateTimeOffset At)? _more;
    private long? _revision;

    /// <summary>A batch is being written.</summary>
    /// <param name="first">The time of its first record.</param>
    public void Begun(DateTimeOffset first)
    {
        lock (_gate)
        {
            _writing = first;
        }
    }

    /// <summary>A batch was written.</summary>
    /// <param name="last">The time of its last record.</param>
    /// <param name="full">Whether it was as large as a batch may be: then there is probably more in the log.</param>
    public void Written(DateTimeOffset last, bool full)
    {
        lock (_gate)
        {
            _writing = null;
            _more = full ? (last, time.GetUtcNow()) : null;
        }
    }

    /// <summary>Ticks until cancelled.</summary>
    /// <param name="ct">Cancelled when this node does not read the consumer any more.</param>
    /// <returns>A task.</returns>
    public async Task RunAsync(CancellationToken ct)
    {
        // Another node may have recorded since: what is disabled is compared again.
        _revision = null;
        lock (_gate)
        {
            (_writing, _more) = (null, null);
        }

        using var timer = new PeriodicTimer(settings.RecordedInterval, time);
        try
        {
            do
            {
                await TickAsync(ct).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Another node records now, or this one stops.
        }
    }

    /// <summary>Says up to when history has recorded, and records the disabled devices when the registry changed. A failure waits for the next tick.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task TickAsync(CancellationToken ct)
    {
        try
        {
            // Revision 0: the registry is not loaded yet, or has nothing. History starts first, and would end every gap of a disabled device.
            if (registry is not null && registry.Revision is not 0 and var revision && revision != _revision)
            {
                await gaps.DisabledAsync(Disabled(registry), time.GetUtcNow(), ct).ConfigureAwait(false);
                _revision = revision;
            }

            await store.RecordedAsync(Until(), _runningSince, settings.RecordedTolerance, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // The database may be unavailable: the next tick tries again, and what this one would have said is not lost.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            HistoryLog.WriteFailed(logger, "recorded-until", ex.GetType().Name);
        }
    }

    private static List<Guid> Disabled(IRegistryReader registry)
    {
        List<Guid> ids = [];
        string? cursor = null;
        do
        {
            var page = registry.QueryDevices(new DeviceQuery(Enabled: false), new PageRequest(DisabledPage, cursor));
            ids.AddRange(page.Items.Select(d => d.Id.Value));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        do
        {
            var page = registry.QueryServers(new ServerQuery(Enabled: false), new PageRequest(DisabledPage, cursor));
            ids.AddRange(page.Items.Select(s => s.Id.Value));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return ids;
    }

    private DateTimeOffset Until()
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            return _writing ?? (_more is { } more && now - more.At < _next ? more.Last : now);
        }
    }
}
