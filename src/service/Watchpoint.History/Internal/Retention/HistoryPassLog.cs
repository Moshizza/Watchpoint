using System.Data.Common;
using Watchpoint.History.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Retention;

/// <summary>What the retention, compression and aggregate passes of this node last did. Thread-safe.</summary>
internal sealed class HistoryPassLog(HistorySettings settings, TimeProvider time)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<HistoryJobKind, Pass> _passes = [];

    public void Succeeded(HistoryJobKind kind)
    {
        lock (_gate)
        {
            _passes[kind] = new Pass(time.GetUtcNow(), 0, null);
        }
    }

    public void Failed(HistoryJobKind kind, Exception error)
    {
        // The code only: a database message can carry row values.
        var code = (error as DbException)?.SqlState ?? error.GetType().Name;
        lock (_gate)
        {
            var pass = _passes.TryGetValue(kind, out var last) ? last : new Pass(time.GetUtcNow(), 0, null);
            _passes[kind] = pass with { Failures = pass.Failures + 1, Error = code };
        }
    }

    /// <summary>The passes that ran; the time since success counts only while a pass fails.</summary>
    public IReadOnlyList<HistoryJob> Snapshot()
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            return [.. _passes.Select(p => new HistoryJob(
                p.Key,
                null,
                true,
                Interval(p.Key),
                p.Value.Failures > 0 ? now - p.Value.Since : null,
                p.Value.Failures,
                p.Value.Error,
                p.Value.Failures > 0 ? now - p.Value.Since : null))];
        }
    }

    private TimeSpan? Interval(HistoryJobKind kind) => kind switch
    {
        HistoryJobKind.Retention => settings.RetentionInterval,
        HistoryJobKind.Aggregates => settings.AggregateRefreshInterval,
        _ => null,
    };

    /// <summary><paramref name="Since"/> is the last success, or the first failure when there was none.</summary>
    private sealed record Pass(DateTimeOffset Since, int Failures, string? Error);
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
