using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Integrations.Internal.Hosting;

/// <summary>A host event queued for the registry: a timeline event, or (without one) a status update.</summary>
internal sealed record HostSignal(Guid HostId, string? GroupKey, HostTimelineEvent? Event);

/// <summary>
/// Queues what the isolated hosts report for the <see cref="HostRegistry"/> (observers must not block, and the registry needs
/// the host directory, which needs the observers).
/// </summary>
internal sealed class HostRegistryFeed : IHostObserver
{
    private readonly Channel<HostSignal> _signals = Channel.CreateUnbounded<HostSignal>(new UnboundedChannelOptions { SingleReader = true });

    public ChannelReader<HostSignal> Reader => _signals.Reader;

    public void OnHostEvent(string hostId, string groupKey, HostState state, HostTimelineEvent timelineEvent)
    {
        if (Guid.TryParse(hostId, out var id))
        {
            _signals.Writer.TryWrite(new HostSignal(id, groupKey, timelineEvent));
        }
    }

    public void OnHostStatus(string hostId)
    {
        if (Guid.TryParse(hostId, out var id))
        {
            _signals.Writer.TryWrite(new HostSignal(id, null, null));
        }
    }

    public void Complete() => _signals.Writer.TryComplete();
}

/// <summary>
/// The integration hosts (IHO §7): the isolated hosts of this node from the host directory, with their stored settings (name,
/// enabled) and timeline. A host is stored the first time it reports; its timeline events are appended as they come.
/// </summary>
internal sealed class HostRegistry(HostRegistryFeed feed, IHostRepository repository, TimeProvider time, ILogger<HostRegistry> logger,
    IIsolatedHostDirectory? directory = null) : IHostRegistry, IHostRegistryStartup, IAsyncDisposable
{
    /// <summary>How long timeline entries are kept.</summary>
    public static readonly TimeSpan EventRetention = TimeSpan.FromDays(30);

    /// <summary>The stored kind of isolated hosts.</summary>
    public const string IsolatedKind = "isolated";

    /// <summary>The stored kind of remote hosts.</summary>
    public const string RemoteKind = "remote";
    private static readonly string VersionConflictCode = CommonErrors.VersionConflict("0", "0").Code.Value;
    private readonly ConcurrentDictionary<Guid, HostRow> _rows = new();
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly string _machine = Environment.MachineName;
    private Task _loop = Task.CompletedTask;
    private DateTimeOffset _lastPurge = DateTimeOffset.MinValue;

    public event Action<HostInfo>? Changed;

    public IReadOnlyList<HostInfo> All
    {
        get
        {
            var ids = new HashSet<Guid>(_rows.Values.Where(IsShown).Select(r => r.Id));
            ids.UnionWith(directory?.Hosts.Select(h => h.Id) ?? []);
            return [.. ids.Select(Info).OfType<HostInfo>().OrderBy(h => h.Name.Default, StringComparer.Ordinal)];
        }
    }

    /// <summary>Loads the stored hosts (disabled ones stay down from the start), then follows what the hosts report.</summary>
    public async Task StartAsync(CancellationToken ct)
    {
        foreach (var row in await repository.ListAsync(ct).ConfigureAwait(false))
        {
            _rows[row.Id] = row;
            if (!row.Enabled && row.Kind == IsolatedKind)
            {
                directory?.SetEnabled(row.Id, false);
            }
        }

        _loop = Task.Run(() => FollowAsync(CancellationToken.None), CancellationToken.None);
    }

    public Result<HostInfo> Get(HostId id) => Info(id.Value) is { } info ? info : NotFound(id);

    public async Task<Result> RestartAsync(HostId id, UserId actor, CancellationToken ct)
    {
        if (Info(id.Value) is not { } info)
        {
            return NotFound(id);
        }

        if (!info.Enabled)
        {
            return Error.Conflict(HostingErrors.HostDisabled, ("host", id.Value.ToString("D")));
        }

        // A host this node has not started since it began has nothing to restart: it starts on first use.
        directory?.Restart(id.Value);
        IntegrationLog.HostRestartedByUser(logger, id.Value, actor);
        await Task.CompletedTask.ConfigureAwait(false);
        return Result.Success();
    }

    public async Task<Result> SetEnabledAsync(HostId id, bool enabled, UserId actor, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (Info(id.Value) is not { } info)
            {
                return NotFound(id);
            }

            var updated = await UpdateAsync(id, new HostUpdate(null, enabled), info.RowVersion, actor, ct).ConfigureAwait(false);
            if (updated.IsSuccess || updated.Error.Code.Value != VersionConflictCode)
            {
                return updated.IsSuccess ? Result.Success() : updated.Error;
            }
        }

        return CommonErrors.VersionConflict("?", "newer");
    }

    public async Task<Result<HostInfo>> UpdateAsync(HostId id, HostUpdate update, long? expectedVersion, UserId actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (Info(id.Value) is null)
        {
            return NotFound(id);
        }

        await _writes.WaitAsync(ct).ConfigureAwait(false);
        HostRow stored;
        try
        {
            var row = await EnsureRowAsync(id.Value, ct).ConfigureAwait(false);
            if (row is null)
            {
                return NotFound(id);
            }

            var expected = expectedVersion ?? row.RowVersion;
            if (expected != row.RowVersion)
            {
                return CommonErrors.VersionConflict(expected.ToString(System.Globalization.CultureInfo.InvariantCulture), row.RowVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            var saved = await repository.UpdateAsync(id.Value, update.Name ?? row.Name, update.Enabled ?? row.Enabled, row.BackupHost, expected, ct).ConfigureAwait(false);
            if (saved is null)
            {
                // Changed on another node meanwhile: read it again for the next attempt.
                if ((await repository.ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(r => r.Id == id.Value) is { } current)
                {
                    _rows[id.Value] = current;
                }

                return CommonErrors.VersionConflict(expected.ToString(System.Globalization.CultureInfo.InvariantCulture), "newer");
            }

            stored = _rows[id.Value] = saved;
            if (update.Enabled is { } enabled && enabled != row.Enabled)
            {
                directory?.SetEnabled(id.Value, enabled);
                IntegrationLog.HostChangedByUser(logger, id.Value, enabled ? "enabled" : "disabled", actor);
            }

            if (update.Name is { } name && name != row.Name)
            {
                IntegrationLog.HostChangedByUser(logger, id.Value, "renamed", actor);
            }
        }
        finally
        {
            _writes.Release();
        }

        var info = Info(stored.Id)!;
        Changed?.Invoke(info);
        return info;
    }

    /// <summary>Stores a newly paired remote host (<c>Unavailable</c> until its first session).</summary>
    public async Task<Result<HostInfo>> AddRemoteAsync(HostRow row, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!await repository.AddAsync(row, ct).ConfigureAwait(false))
        {
            return Error.Conflict(HostingErrors.PairingCodeInvalid, ("host", row.Id.ToString("D")));
        }

        _rows[row.Id] = row with { RowVersion = 0 };
        var info = Info(row.Id)!;
        Changed?.Invoke(info);
        return info;
    }

    public async Task<Result<IReadOnlyList<HostTimelineEntry>>> TimelineAsync(HostId id, DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
    {
        if (Info(id.Value) is null)
        {
            return NotFound(id);
        }

        var rows = await repository.EventsAsync(id.Value, from, until, ct).ConfigureAwait(false);
        return Result.Success<IReadOnlyList<HostTimelineEntry>>([.. rows.Select(r =>
        {
            var details = HostEventDetails.Deserialize(r.Details);
            return new HostTimelineEntry(r.At, r.Kind, details.Detail) { ExitCode = details.ExitCode, StderrTail = details.StderrTail ?? [] };
        })]);
    }

    public async ValueTask DisposeAsync()
    {
        feed.Complete();
        await _loop.ConfigureAwait(false);
        _writes.Dispose();
    }

    private static Error NotFound(HostId id) => Error.NotFound(HostingErrors.HostNotFound, ("host", id.Value.ToString("D")));

    /// <summary>Isolated hosts of other machines (other nodes) are theirs to show.</summary>
    private bool IsShown(HostRow row) => row.Kind != IsolatedKind || string.Equals(row.Machine, _machine, StringComparison.OrdinalIgnoreCase);

    private HostInfo? Info(Guid id)
    {
        var snapshot = directory?.Find(id);
        _rows.TryGetValue(id, out var row);
        if (snapshot is null && (row is null || !IsShown(row)))
        {
            return null;
        }

        var resources = snapshot?.Status is { } status
            ? new HostResourceStatus(status.CpuPercent, status.WorkingSetBytes, status.ManagedBytes, status.Threads, status.BufferedObservations,
                snapshot.Limits.MemoryLimitMb, snapshot.Limiter)
            : null;
        var groupKey = snapshot?.GroupKey ?? row?.IsolationGroupKey;
        var remote = row?.Kind == RemoteKind;
        return new HostInfo(HostId.From(id), remote ? HostKind.Remote : HostKind.Isolated, row?.Name ?? LocalizedName.Of(groupKey ?? id.ToString("D")),
            snapshot?.State ?? (remote ? HostState.Unavailable : HostState.Stopped), snapshot?.Version ?? row?.Version, snapshot?.Os ?? row?.Os, snapshot?.Arch ?? row?.Arch,
            row?.Machine ?? _machine, snapshot?.LastSeen ?? row?.LastSeen, [.. snapshot?.Connections.Select(ConnectionId.From) ?? []], resources, groupKey,
            row?.BackupHost is { } backup ? HostId.From(backup) : null, row?.Enabled ?? snapshot?.Enabled ?? true)
        {
            RowVersion = row?.RowVersion ?? 0,
            Restarts = snapshot?.Restarts ?? 0,
        };
    }

    private async Task<HostRow?> EnsureRowAsync(Guid id, CancellationToken ct)
    {
        if (_rows.TryGetValue(id, out var row))
        {
            return row;
        }

        if (directory?.Find(id) is not { } snapshot)
        {
            return null;
        }

        row = await repository.EnsureAsync(new HostRow(id, IsolatedKind, LocalizedName.Of(snapshot.GroupKey), true, _machine, snapshot.GroupKey)
        {
            Version = snapshot.Version,
            Os = snapshot.Os,
            Arch = snapshot.Arch,
        }, ct).ConfigureAwait(false);
        _rows[id] = row;
        if (!row.Enabled)
        {
            directory.SetEnabled(id, false);
        }

        return row;
    }

    private async Task FollowAsync(CancellationToken ct)
    {
        await foreach (var signal in feed.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            try
            {
                if (signal.Event is { } timelineEvent)
                {
                    await RecordAsync(signal.HostId, timelineEvent, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                IntegrationLog.HostStoreFailed(logger, ex, signal.HostId);
            }

            if (Info(signal.HostId) is { } info)
            {
                Changed?.Invoke(info);
            }
        }
    }

    private async Task RecordAsync(Guid id, HostTimelineEvent timelineEvent, CancellationToken ct)
    {
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureRowAsync(id, ct).ConfigureAwait(false);
        }
        finally
        {
            _writes.Release();
        }

        await repository.AppendEventsAsync([new HostEventRow(id, timelineEvent.At, timelineEvent.Kind,
            HostEventDetails.Serialize(new HostEventDetails(timelineEvent.Detail, timelineEvent.ExitCode, timelineEvent.StderrTail.Count == 0 ? null : timelineEvent.StderrTail)))], ct)
            .ConfigureAwait(false);
        if (timelineEvent.Kind == "ready" && directory?.Find(id) is { } snapshot)
        {
            await repository.ReportAsync(id, snapshot.Version, snapshot.Os, snapshot.Arch, timelineEvent.At, ct).ConfigureAwait(false);
            if (_rows.TryGetValue(id, out var row))
            {
                _rows[id] = row with { Version = snapshot.Version ?? row.Version, Os = snapshot.Os ?? row.Os, Arch = snapshot.Arch ?? row.Arch, LastSeen = timelineEvent.At };
            }
        }

        var now = time.GetUtcNow();
        if (now - _lastPurge >= TimeSpan.FromDays(1))
        {
            _lastPurge = now;
            await repository.PurgeEventsAsync(now - EventRetention, ct).ConfigureAwait(false);
        }
    }
}
