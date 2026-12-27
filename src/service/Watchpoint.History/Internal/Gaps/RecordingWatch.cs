using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Gaps;

/// <summary>
/// Runs beside the consumer of property values, on the node that reads it (spec HIS §5.1). It says up to when history has recorded, so that the time
/// in which no node ran is found after a crash, and compares the devices with the registry when that changes: which are disabled, which were moved.
/// </summary>
internal sealed class RecordingWatch(IHistoryStore store, GapRecorder gaps, HistorySettings settings, TimeProvider time, ILogger<RecordingWatch> logger, IRegistryReader? registry = null)
{
    /// <summary>All in one page: a page of a later registry could lack a device that is there.</summary>
    private static readonly PageRequest _all = new(int.MaxValue);

    /// <summary>In whole milliseconds, as the times in the log are: a record made right after the start is not one from before it.</summary>
    private readonly DateTimeOffset _runningSince = Milliseconds(time.GetUtcNow());
    private readonly Lock _gate = new();
    private DateTimeOffset _quietSince = time.GetUtcNow();
    private DateTimeOffset? _writing;
    private DateTimeOffset? _more;
    private DateTimeOffset? _lastBefore;
    private bool _caughtUp;
    private bool _resumed;
    private long? _revision;
    private DateTimeOffset? _changedAt;
    private Dictionary<Guid, Guid?>? _homes;

    /// <summary>A batch is being written.</summary>
    /// <param name="records">Its records.</param>
    public void Begun(IReadOnlyList<LogRecord> records)
    {
        lock (_gate)
        {
            _writing = records[0].Envelope.Ts;
        }
    }

    /// <summary>A batch was written.</summary>
    /// <param name="records">Its records.</param>
    /// <param name="full">Whether it was as large as a batch may be: then there is probably more in the log.</param>
    public void Written(IReadOnlyList<LogRecord> records, bool full)
    {
        lock (_gate)
        {
            _writing = null;
            _more = full ? records[^1].Envelope.Ts : null;
            _caughtUp |= !full;
            _quietSince = time.GetUtcNow();
            if (!_resumed)
            {
                foreach (var ts in records.Select(r => r.Envelope.Ts).Where(ts => ts < _runningSince && !(ts <= _lastBefore)))
                {
                    _lastBefore = ts;
                }
            }
        }
    }

    /// <summary>
    /// Ticks until cancelled. Changes of the registry are collected for <see cref="HistorySettings.RegistryCompareDelay"/> and compared once, with the
    /// time of the first of them: an import makes hundreds.
    /// </summary>
    /// <param name="ct">Cancelled when this node does not read the consumer any more.</param>
    /// <returns>A task.</returns>
    public async Task RunAsync(CancellationToken ct)
    {
        // Another node may have recorded since.
        Begin();
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, RegistryChangedEventArgs e)
        {
            lock (_gate)
            {
                _changedAt ??= time.GetUtcNow();
                changed.TrySetResult();
            }
        }

        registry?.Changed += OnChanged;
        using var timer = new PeriodicTimer(settings.RecordedInterval, time);
        try
        {
            await TickAsync(ct).ConfigureAwait(false);
            var tick = timer.WaitForNextTickAsync(ct).AsTask();
            Task? collected = null;
            while (true)
            {
                var done = await Task.WhenAny(tick, collected ?? changed.Task).ConfigureAwait(false);
                await done.ConfigureAwait(false);
                if (done == tick)
                {
                    tick = timer.WaitForNextTickAsync(ct).AsTask();
                    await TickAsync(ct).ConfigureAwait(false);
                }
                else if (collected is null)
                {
                    collected = Task.Delay(settings.RegistryCompareDelay, time, ct);
                }
                else
                {
                    collected = null;
                    lock (_gate)
                    {
                        changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    }

                    await TryAsync(CompareIfChangedAsync, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Another node records now, or this one stops.
        }
        finally
        {
            registry?.Changed -= OnChanged;
        }
    }

    /// <summary>This node begins to read the consumer.</summary>
    public void Begin()
    {
        lock (_gate)
        {
            (_writing, _more, _caughtUp, _resumed, _quietSince) = (null, null, false, false, time.GetUtcNow());
        }

        (_revision, _homes) = (null, null);
    }

    /// <summary>Compares the registry when it changed, and says up to when history has recorded. A failure waits for the next tick.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task TickAsync(CancellationToken ct)
    {
        await TryAsync(CompareIfChangedAsync, ct).ConfigureAwait(false);
        await TryAsync(SayRecordedAsync, ct).ConfigureAwait(false);
    }

    private async Task TryAsync(Func<CancellationToken, Task> step, CancellationToken ct)
    {
        try
        {
            await step(ct).ConfigureAwait(false);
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

    private async Task SayRecordedAsync(CancellationToken ct)
    {
        var (until, caughtUp, lastBefore) = State();
        if (!caughtUp)
        {
            // What the log holds from before the start may still come, and says until when a node ran.
            return;
        }

        if (!_resumed)
        {
            await store.ResumedAsync(_runningSince, lastBefore, settings.RecordedTolerance, ct).ConfigureAwait(false);
            _resumed = true;
        }

        await store.RecordedAsync(until, time.GetUtcNow(), ct).ConfigureAwait(false);
    }

    private async Task CompareIfChangedAsync(CancellationToken ct)
    {
        // Revision 0: the registry is not loaded yet, or has nothing. History starts first, and every device would look deleted.
        if (registry is not null && registry.Revision is not 0 and var revision && revision != _revision)
        {
            _revision = await CompareAsync(registry, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Up to when history has recorded, and whether what the log held from before the start has been read.</summary>
    private (DateTimeOffset Until, bool CaughtUp, DateTimeOffset? LastBefore) State()
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            var quiet = _writing is null && now - _quietSince >= settings.RecordedInterval / 3;
            return (_writing ?? (quiet ? now : _more ?? now), _caughtUp || quiet, _lastBefore);
        }
    }

    /// <summary>Records what changed in the registry since the last time.</summary>
    /// <returns>The revision that was read.</returns>
    private async Task<long> CompareAsync(IRegistryReader registry, CancellationToken ct)
    {
        DateTimeOffset at;
        lock (_gate)
        {
            at = _changedAt ?? time.GetUtcNow();
            _changedAt = null;
        }

        try
        {
            long revision;
            IReadOnlyList<Device> devices;
            Dictionary<ServerId, Server> servers;
            do
            {
                revision = registry.Revision;
                devices = registry.QueryDevices(new DeviceQuery(), _all).Items;
                servers = registry.QueryServers(new ServerQuery(), _all).Items.ToDictionary(s => s.Id);
            }
            while (registry.Revision != revision);

            await gaps.DisabledAsync([.. devices.Where(d => !d.Enabled).Select(d => d.Id.Value), .. servers.Values.Where(s => !s.Enabled).Select(s => s.Id.Value)], at, ct).ConfigureAwait(false);

            var homes = servers.Values.ToDictionary(s => s.Id, s => HomeOf(s, servers));
            _homes ??= new(await store.GetHomesAsync(ct).ConfigureAwait(false));
            List<HistoryHome> changes = [];
            HashSet<Guid> there = [];
            foreach (var device in devices)
            {
                var home = homes.GetValueOrDefault(device.ServerId);
                there.Add(device.Id.Value);
                var known = _homes.TryGetValue(device.Id.Value, out var before);
                if (!known || before != home)
                {
                    changes.Add(new HistoryHome(device.Id.Value, home, known));
                }
            }

            changes.AddRange(_homes.Where(h => h.Value is not null && !there.Contains(h.Key)).Select(h => new HistoryHome(h.Key, null, false)));
            if (changes.Count > 0)
            {
                await store.WriteHomesAsync(changes, at, ct).ConfigureAwait(false);
                foreach (var change in changes)
                {
                    _homes[change.DeviceId] = change.Home;
                }
            }

            return revision;
        }
        catch
        {
            lock (_gate)
            {
                _changedAt = at < _changedAt ? at : _changedAt ?? at;
            }

            throw;
        }
    }

    private static DateTimeOffset Milliseconds(DateTimeOffset time) => time.AddTicks(-(time.Ticks % TimeSpan.TicksPerMillisecond));

    /// <summary>One id for the connection and the servers a device of a server is behind: their gaps are those of the device.</summary>
    private static Guid HomeOf(Server server, Dictionary<ServerId, Server> servers)
    {
        List<byte> ids = [.. server.ConnectionId.Value.ToByteArray()];
        HashSet<ServerId> seen = [];
        for (var at = server; at is not null && seen.Add(at.Id); at = at.ParentId is { } parent ? servers.GetValueOrDefault(parent) : null)
        {
            ids.AddRange(at.Id.Value.ToByteArray());
        }

        return new Guid(SHA256.HashData([.. ids]).AsSpan(0, 16));
    }
}
