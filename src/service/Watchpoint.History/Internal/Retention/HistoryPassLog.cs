using System.Data.Common;
using Watchpoint.History.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Retention;

/// <summary>What the retention, compression, aggregate and privacy passes of this node last did. Thread-safe.</summary>
internal sealed class HistoryPassLog(HistorySettings settings, TimeProvider time)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<HistoryJobKind, Pass> _passes = [];
    private bool _archivedElsewhere;
    private long? _historyBytes;

    /// <summary>Whether this node has no archive while another one has.</summary>
    public void ArchivedElsewhere(bool value)
    {
        lock (_gate)
        {
            _archivedElsewhere = value;
        }
    }

    /// <summary>The size of the history, which grows while the archive waits.</summary>
    public void Size(long bytes)
    {
        lock (_gate)
        {
            _historyBytes = bytes;
        }
    }

    public void Succeeded(HistoryJobKind kind, TimeSpan late = default, int? days = null)
    {
        lock (_gate)
        {
            _passes[kind] = new Pass(time.GetUtcNow(), 0, null, late, days);
        }
    }

    public void Failed(HistoryJobKind kind, Exception error, string? reason = null)
    {
        // The code only: a database message can carry row values.
        var code = (error as DbException)?.SqlState ?? reason ?? error.GetType().Name;
        lock (_gate)
        {
            var pass = _passes.TryGetValue(kind, out var last) ? last : new Pass(time.GetUtcNow(), 0, null);
            _passes[kind] = pass with { Failures = pass.Failures + 1, Error = code };
        }
    }

    /// <summary>How long the work of a pass has been due; zero when none is.</summary>
    public void Behind(HistoryJobKind kind, TimeSpan late, int? days = null)
    {
        lock (_gate)
        {
            _passes[kind] = (_passes.TryGetValue(kind, out var last) ? last : new Pass(time.GetUtcNow(), 0, null)) with { Late = late, Days = days };
        }
    }

    /// <summary>The passes that ran; the time since success counts only while a pass fails.</summary>
    public IReadOnlyList<HistoryJob> Snapshot()
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            IEnumerable<HistoryJob> elsewhere = _archivedElsewhere ? [new HistoryJob(HistoryJobKind.Archive, null, false, null, null, 0, null, null)] : [];
            return [.. elsewhere, .. _passes.Select(p => new HistoryJob(
                p.Key,
                null,
                true,
                Interval(p.Key),
                p.Value.Failures > 0 ? now - p.Value.Since : null,
                p.Value.Failures,
                p.Value.Error,
                Late(p.Value, now),
                p.Value.Days,
                p.Key == HistoryJobKind.Archive ? _historyBytes : null))];
        }
    }

    private static TimeSpan? Late(Pass pass, DateTimeOffset now)
    {
        var failing = pass.Failures > 0 ? now - pass.Since : TimeSpan.Zero;
        var late = failing > pass.Late ? failing : pass.Late;
        return late > TimeSpan.Zero ? late : null;
    }

    private TimeSpan? Interval(HistoryJobKind kind) => kind switch
    {
        HistoryJobKind.Retention => settings.RetentionInterval,
        HistoryJobKind.Aggregates => settings.AggregateRefreshInterval,

        // A day becomes due per day: two missed runs are two days behind.
        HistoryJobKind.Privacy or HistoryJobKind.Archive => TimeSpan.FromDays(1),
        _ => null,
    };

    /// <summary><paramref name="Since"/> is the last success, or the first failure when there was none.</summary>
    private sealed record Pass(DateTimeOffset Since, int Failures, string? Error, TimeSpan Late = default, int? Days = null);
}

/// <summary>The policy jobs of the store and the passes of this node.</summary>
internal sealed class HistoryMaintenance(IHistoryStore store, HistoryPassLog passes) : IHistoryMaintenance
{
    public IReadOnlyList<HistoryJob> Passes() => passes.Snapshot();

    public async ValueTask<HistoryMaintenanceStatus> GetAsync(CancellationToken ct)
    {
        try
        {
            var jobs = await store.GetPolicyJobsAsync(ct).ConfigureAwait(false);
            return jobs is null
                ? new HistoryMaintenanceStatus(HistoryPolicyJobs.None, [])
                : new HistoryMaintenanceStatus(HistoryPolicyJobs.Read, jobs);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Reported as unreadable every few seconds, not thrown; the database item says when it is down.
        catch (Exception)
#pragma warning restore CA1031
        {
            return new HistoryMaintenanceStatus(HistoryPolicyJobs.Unreadable, []);
        }
    }
}
