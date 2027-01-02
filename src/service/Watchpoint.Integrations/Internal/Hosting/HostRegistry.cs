using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Kernel.Cluster;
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
    IIsolatedHostDirectory? directory = null, IRemoteHosts? remote = null, IPairingRepository? pairing = null,
    Func<IEnumerable<Connection>>? connections = null, IAuditSink? audit = null, IWorkOwnership? ownership = null,
    Func<IRemoteHostAdmission?>? admission = null) : IHostRegistry, IHostRegistryStartup, IAsyncDisposable
{
    /// <summary>How long timeline entries are kept.</summary>
    public static readonly TimeSpan EventRetention = TimeSpan.FromDays(30);

    /// <summary>How often a node of a cluster reads the remote hosts changed on other nodes (IHO §9).</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(2);

    /// <summary>How long a remote host must have had no link before another computer of its name takes its place: a working one tries again at least every minute (IHO §9).</summary>
    public static readonly TimeSpan GoneAfter = TimeSpan.FromMinutes(5);

    /// <summary>How long such a read may take.</summary>
    public static readonly TimeSpan RefreshTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The stored kind of isolated hosts.</summary>
    public const string IsolatedKind = "isolated";

    /// <summary>The stored kind of remote hosts.</summary>
    public const string RemoteKind = "remote";
    private static readonly string VersionConflictCode = CommonErrors.VersionConflict("0", "0").Code.Value;
    private readonly ConcurrentDictionary<Guid, HostRow> _rows = new();
    private readonly ConcurrentDictionary<string, byte> _revoked = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly string _machine = Environment.MachineName;
    private readonly CancellationTokenSource _stopping = new();
    private Task _loop = Task.CompletedTask;
    private Task _refresh = Task.CompletedTask;
    private int _disposed;
    private DateTimeOffset _lastPurge = DateTimeOffset.MinValue;

    private DateTimeOffset _started;
    private volatile bool _loaded;

    public event Action<HostInfo>? Changed;

    /// <inheritdoc />
    public bool Loaded => _loaded;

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

        foreach (var thumbprint in await (pairing?.RevokedAsync(ct) ?? Task.FromResult<IReadOnlyList<string>>([])).ConfigureAwait(false))
        {
            _revoked[thumbprint.ToUpperInvariant()] = 0;
        }

        _started = time.GetUtcNow();
        _loaded = true;
        _loop = Task.Run(() => FollowAsync(CancellationToken.None), CancellationToken.None);
        if (IsClustered)
        {
            _refresh = RefreshLoopAsync(new PeriodicTimer(RefreshInterval, time), _stopping.Token);
        }
    }

    private bool IsClustered => ownership is { IsClustered: true };

    /// <summary>The credential of a paired remote host (the link authenticator's lookup, from memory).</summary>
    public RemoteHostCredential? Credential(Guid id) =>
        _rows.TryGetValue(id, out var row) && row.Kind == RemoteKind ? new RemoteHostCredential(id, row.Enabled, row.CertThumbprint, row.CertPreviousThumbprint) : null;

    /// <summary>Whether a remote host certificate was revoked (its host deleted).</summary>
    public bool IsRevoked(string thumbprint) => _revoked.ContainsKey(thumbprint.ToUpperInvariant());

    /// <summary>
    /// Stores a remote host's certificate. A renewal keeps the current one as previous (accepted until the host connects with
    /// the new one); <paramref name="renewal"/> <see langword="false"/> with the current thumbprint forgets the previous one.
    /// </summary>
    public async Task SetCertificateAsync(Guid id, string thumbprint, DateTimeOffset notAfter, bool renewal, CancellationToken ct)
    {
        string? name;
        await RefreshAsync(ct).ConfigureAwait(false);
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_rows.TryGetValue(id, out var row) || row.Kind != RemoteKind)
            {
                return;
            }

            var previous = renewal ? row.CertThumbprint : null;
            var end = renewal ? notAfter : row.CertNotAfter ?? notAfter;
            await repository.SetCertificateAsync(id, thumbprint, end, previous, ct).ConfigureAwait(false);
            _rows[id] = row with { CertThumbprint = thumbprint, CertNotAfter = end, CertPreviousThumbprint = previous };
            if (!renewal)
            {
                return;
            }

            name = row.Name.Default;
        }
        finally
        {
            _writes.Release();
        }

        if (audit is not null)
        {
            await audit.WriteAsync(new AuditRecord(new AuditAction("integrations.hostCertificateRenewed"), AuditOutcome.Success,
                AuditActor.System("remote-host:" + id.ToString("D")), [new AuditObjectRef("integrations.host", id)], null,
                System.Text.Json.JsonSerializer.SerializeToElement(new Dictionary<string, string?>
                {
                    ["name"] = name,
                    ["thumbprint"] = thumbprint,
                    ["notAfter"] = notAfter.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                }),
                AuditSeverity.Sensitive), ct).ConfigureAwait(false);
        }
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

        // A host this node has not started since it began has nothing to restart: it starts on first use. A remote host is told to
        // shut down: its service manager starts it again and it opens a new session.
        if (info.Kind == HostKind.Remote)
        {
            remote?.Disconnect(id.Value, "restart");
        }
        else
        {
            directory?.Restart(id.Value);
        }

        IntegrationLog.HostRestartedByUser(logger, id.Value, actor);
        if (audit is not null)
        {
            await audit.WriteAsync(new AuditRecord(new AuditAction("integrations.hostRestarted"), AuditOutcome.Success,
                AuditActor.User(actor.Value, actor.Value.ToString("D")), [new AuditObjectRef("integrations.host", id.Value)], null,
                System.Text.Json.JsonSerializer.SerializeToElement(new Dictionary<string, string?> { ["name"] = info.Name.Default, ["kind"] = info.Kind.ToString() }),
                AuditSeverity.Normal), ct).ConfigureAwait(false);
        }

        return Result.Success();
    }

    public async Task<Result> SetEnabledAsync(HostId id, bool enabled, UserId actor, CancellationToken ct)
    {
        await RefreshAsync(ct).ConfigureAwait(false);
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
        await RefreshAsync(ct).ConfigureAwait(false);
        if (Info(id.Value) is not { } host)
        {
            return NotFound(id);
        }

        if (update.ChangesBackupHost && update.BackupHost is { } backup
            && (backup.Value == id.Value || !_rows.TryGetValue(backup.Value, out var backupRow) || backupRow.Kind != RemoteKind || host.Kind != HostKind.Remote))
        {
            // Another paired remote host, for a remote host (IHO §9).
            return CommonErrors.ValidationFailed([FieldError.Create("/backupHost", ErrorCode.FromTrusted(HostingErrors.HostNotFound), ("host", backup.Value.ToString("D")))]);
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

            if (update.Enabled == true && row is { Enabled: false, Kind: RemoteKind } && Admit() is { IsSuccess: false } full)
            {
                return full.Error;
            }

            var backupHost = update.ChangesBackupHost ? update.BackupHost?.Value : row.BackupHost;
            var saved = await repository.UpdateAsync(id.Value, update.Name ?? row.Name, update.Enabled ?? row.Enabled, backupHost, expected, ct).ConfigureAwait(false);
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
                if (row.Kind == RemoteKind)
                {
                    if (!enabled)
                    {
                        // Its handshakes are refused from now on (Credential); its live session ends.
                        remote?.Disconnect(id.Value, "disabled");
                    }
                }
                else
                {
                    directory?.SetEnabled(id.Value, enabled);
                }

                IntegrationLog.HostChangedByUser(logger, id.Value, enabled ? "enabled" : "disabled", actor);
            }

            if (backupHost != row.BackupHost)
            {
                IntegrationLog.HostChangedByUser(logger, id.Value, backupHost is { } b ? "backup host set to " + b.ToString("D") : "backup host removed", actor);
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

    public async Task<Result> DeleteAsync(HostId id, UserId actor, CancellationToken ct)
    {
        await RefreshAsync(ct).ConfigureAwait(false);
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        HostRow row;
        try
        {
            if (!_rows.TryGetValue(id.Value, out var found) || found.Kind != RemoteKind)
            {
                // Isolated hosts come and go with their connections; only remote hosts are deleted.
                return NotFound(id);
            }

            row = found;
            var placed = (connections?.Invoke() ?? []).Where(c => c.HostId?.Value == id.Value).Select(c => c.Id.Value.ToString("D")).ToList();
            var backupOf = _rows.Values.Where(r => r.BackupHost == id.Value).Select(r => r.Id.ToString("D")).ToList();
            if (placed.Count > 0 || backupOf.Count > 0)
            {
                return Error.Conflict(HostingErrors.HostInUse, ("host", id.Value.ToString("D")), ("connections", placed.Count), ("backupOf", string.Join(",", backupOf)));
            }

            // Revoked first: from here on no handshake with its certificates succeeds, even if the delete below fails.
            List<string> thumbprints = [.. new[] { row.CertThumbprint, row.CertPreviousThumbprint }.OfType<string>()];
            foreach (var thumbprint in thumbprints)
            {
                _revoked[thumbprint.ToUpperInvariant()] = 0;
            }

            if (pairing is not null && thumbprints.Count > 0)
            {
                await pairing.RevokeAsync(thumbprints, id.Value, time.GetUtcNow(), row.CertNotAfter ?? time.GetUtcNow().AddYears(1), ct).ConfigureAwait(false);
            }

            await repository.DeleteAsync(id.Value, ct).ConfigureAwait(false);
            _rows.TryRemove(id.Value, out _);
            remote?.Disconnect(id.Value, "revoked");
            IntegrationLog.RemoteHostDeleted(logger, id.Value, actor, thumbprints.Count);
        }
        finally
        {
            _writes.Release();
        }

        if (audit is not null)
        {
            await audit.WriteAsync(new AuditRecord(new AuditAction("integrations.hostDeleted"), AuditOutcome.Success,
                AuditActor.User(actor.Value, actor.Value.ToString("D")), [new AuditObjectRef("integrations.host", id.Value)], null,
                System.Text.Json.JsonSerializer.SerializeToElement(new Dictionary<string, string?> { ["name"] = row.Name.Default, ["machine"] = row.Machine, ["thumbprint"] = row.CertThumbprint }),
                AuditSeverity.Sensitive), ct).ConfigureAwait(false);
        }

        return Result.Success();
    }

    /// <summary>Whether the licence has room for one more remote host (LIC §10). Of two nodes at the same moment, both may say yes.</summary>
    private Result Admit() => admission?.Invoke()?.Admit(_rows.Values.Count(r => r is { Kind: RemoteKind, Enabled: true })) ?? Result.Success();

    /// <summary>
    /// Whether a remote host on <paramref name="machine"/> may be paired: the licence has room, or it comes in the place of the one host of that machine
    /// (a repaired computer), which then is switched off. Not in a cluster: a node sees its own links only, so it cannot know that the one before is gone.
    /// </summary>
    /// <param name="machine">The machine, or <see langword="null"/> when it is not known yet.</param>
    /// <param name="now">Whether it is paired now: then the one before must be away.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success or the refusal.</returns>
    public async Task<Result> AdmitAsync(string? machine, bool now, CancellationToken ct)
    {
        await RefreshAsync(ct).ConfigureAwait(false);
        return Admit() is { IsSuccess: false } full && Before(machine, now) is null ? full : Result.Success();
    }

    private HostRow? Before(string? machine, bool away) =>
        machine is not null && !IsClustered
            && _rows.Values.Where(r => r is { Kind: RemoteKind, Enabled: true } && string.Equals(r.Machine, machine.Trim(), StringComparison.OrdinalIgnoreCase)).ToList() is [var only]
            && (!away || IsGone(only.Id)) ? only : null;

    /// <summary>Whether this node had no link of the host for a while, its own start included: a host that only reconnects is not gone.</summary>
    private bool IsGone(Guid id)
    {
        var host = remote?.Find(id);
        var since = host?.UnavailableSince is { } lost && lost > _started ? lost : _started;
        return host is not { State: HostState.Ready } && time.GetUtcNow() - since >= GoneAfter;
    }

    /// <summary>Stores a newly paired remote host (<c>Unavailable</c> until its first session).</summary>
    /// <param name="row">The host.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The host that was switched off for it, if any.</returns>
    public async Task<Result<HostId?>> AddRemoteAsync(HostRow row, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        HostRow? before = null;
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Admit() is { IsSuccess: false } full)
            {
                if (Before(row.Machine, away: true) is not { } old)
                {
                    return full.Error;
                }

                before = await repository.UpdateAsync(old.Id, old.Name, enabled: false, old.BackupHost, old.RowVersion, ct).ConfigureAwait(false);
                if (before is null)
                {
                    return CommonErrors.VersionConflict(old.RowVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), "newer");
                }

                _rows[old.Id] = before;
                remote?.Disconnect(old.Id, "disabled");
                IntegrationLog.HostReplaced(logger, old.Id, row.Id);
            }

            if (!await repository.AddAsync(row, ct).ConfigureAwait(false))
            {
                return Error.Conflict(HostingErrors.PairingCodeInvalid, ("host", row.Id.ToString("D")));
            }

            _rows[row.Id] = row with { RowVersion = 0 };
        }
        finally
        {
            _writes.Release();
        }

        if (before is not null && Info(before.Id) is { } replaced)
        {
            Changed?.Invoke(replaced);
        }

        Changed?.Invoke(Info(row.Id)!);
        return Result.Success<HostId?>(before is null ? null : HostId.From(before.Id));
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
        // Registered as several services: the container disposes it once for each.
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        await _refresh.ConfigureAwait(false);
        feed.Complete();
        await _loop.ConfigureAwait(false);
        _writes.Dispose();
        _stopping.Dispose();
    }

    private async Task RefreshLoopAsync(PeriodicTimer timer, CancellationToken ct)
    {
        using var ticks = timer;
        var failed = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ticks.WaitForNextTickAsync(ct).ConfigureAwait(false);
                using var timeout = new CancellationTokenSource(RefreshTimeout, time);
                using var reading = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                await RefreshAsync(reading.Token).ConfigureAwait(false);
                failed = false;
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (!failed)
                {
                    IntegrationLog.OtherNodesNotRead(logger, ex, "remote hosts");
                }

                failed = true;
            }
        }
    }

    /// <summary>
    /// In a cluster, takes over the remote hosts as they are stored now, with the revoked certificates: another node may have
    /// paired, renewed, changed or deleted them. A host disabled or deleted there loses its session on this node.
    /// </summary>
    private async Task RefreshAsync(CancellationToken ct)
    {
        if (!IsClustered)
        {
            return;
        }

        List<Guid> changed = [];
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var stored = (await repository.ListAsync(ct).ConfigureAwait(false)).Where(r => r.Kind == RemoteKind).ToDictionary(r => r.Id);

            // Read after the rows: a host is revoked before it is deleted.
            foreach (var thumbprint in await (pairing?.RevokedAsync(ct) ?? Task.FromResult<IReadOnlyList<string>>([])).ConfigureAwait(false))
            {
                _revoked[thumbprint.ToUpperInvariant()] = 0;
            }

            foreach (var row in stored.Values)
            {
                _rows.TryGetValue(row.Id, out var known);
                if (known is not null && Facts(known).Equals(Facts(row)))
                {
                    continue;
                }

                _rows[row.Id] = row;
                changed.Add(row.Id);
                if (known is { Enabled: true } && !row.Enabled)
                {
                    remote?.Disconnect(row.Id, "disabled");
                }
            }

            foreach (var gone in _rows.Values.Where(r => r.Kind == RemoteKind && !stored.ContainsKey(r.Id)).Select(r => r.Id).ToList())
            {
                _rows.TryRemove(gone, out _);
                remote?.Disconnect(gone, "revoked");
            }
        }
        finally
        {
            _writes.Release();
        }

        foreach (var id in changed)
        {
            if (Info(id) is { } info)
            {
                Changed?.Invoke(info);
            }
        }

        // A new name has a new row version.
        static object Facts(HostRow r) => (r.RowVersion, r.Enabled, r.BackupHost, r.CertThumbprint, r.CertPreviousThumbprint, r.CertNotAfter, r.Version, r.Os, r.Arch, r.LastSeen);
    }

    private static Error NotFound(HostId id) => Error.NotFound(HostingErrors.HostNotFound, ("host", id.Value.ToString("D")));

    /// <summary>Isolated hosts of other machines (other nodes) are theirs to show.</summary>
    private bool IsShown(HostRow row) => row.Kind != IsolatedKind || string.Equals(row.Machine, _machine, StringComparison.OrdinalIgnoreCase);

    private HostInfo? Info(Guid id)
    {
        _rows.TryGetValue(id, out var row);
        if (row?.Kind == RemoteKind)
        {
            return RemoteInfo(row);
        }

        var snapshot = directory?.Find(id);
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

    private HostInfo RemoteInfo(HostRow row)
    {
        var snapshot = remote?.Find(row.Id);
        var resources = snapshot?.Status is { } status
            ? new HostResourceStatus(status.CpuPercent, status.WorkingSetBytes, status.ManagedBytes, status.Threads, status.BufferedObservations, 0, "remote")
            : null;
        return new HostInfo(HostId.From(row.Id), HostKind.Remote, row.Name, snapshot?.State ?? HostState.Unavailable, snapshot?.Version ?? row.Version,
            snapshot?.Os ?? row.Os, snapshot?.Arch ?? row.Arch, row.Machine, snapshot?.LastSeen ?? row.LastSeen,
            [.. snapshot?.Connections.Select(ConnectionId.From) ?? []], resources, null, row.BackupHost is { } backup ? HostId.From(backup) : null, row.Enabled)
        {
            RowVersion = row.RowVersion,
            Address = snapshot?.State == HostState.Ready ? snapshot.Address : null,
            UnavailableSince = snapshot?.UnavailableSince,
            BufferDropped = snapshot?.BufferDropped ?? 0,
            CertificateNotAfter = row.CertNotAfter,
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

    /// <summary>
    /// Stores what a host reported. All of it holds the lock of the writes: a host deleted or changed meanwhile would otherwise be put back as it was read before.
    /// </summary>
    private async Task RecordAsync(Guid id, HostTimelineEvent timelineEvent, CancellationToken ct)
    {
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await EnsureRowAsync(id, ct).ConfigureAwait(false) is not { } row)
            {
                // A remote host deleted meanwhile, or one never paired: nothing to record it on.
                return;
            }

            await repository.AppendEventsAsync([new HostEventRow(id, timelineEvent.At, timelineEvent.Kind,
                HostEventDetails.Serialize(new HostEventDetails(timelineEvent.Detail, timelineEvent.ExitCode, timelineEvent.StderrTail.Count == 0 ? null : timelineEvent.StderrTail)))], ct)
                .ConfigureAwait(false);
            if (timelineEvent.Kind is "ready" or "resumed"
                && (directory?.Find(id) is { } snapshot ? (snapshot.Version, snapshot.Os, snapshot.Arch) : remote?.Find(id) is { } remoteSnapshot ? (remoteSnapshot.Version, remoteSnapshot.Os, remoteSnapshot.Arch) : default)
                    is { Version: not null } software)
            {
                await repository.ReportAsync(id, software.Version, software.Os, software.Arch, timelineEvent.At, ct).ConfigureAwait(false);
                _rows[id] = row with { Version = software.Version ?? row.Version, Os = software.Os ?? row.Os, Arch = software.Arch ?? row.Arch, LastSeen = timelineEvent.At };
            }
        }
        finally
        {
            _writes.Release();
        }

        var now = time.GetUtcNow();
        if (now - _lastPurge >= TimeSpan.FromDays(1))
        {
            _lastPurge = now;
            await repository.PurgeEventsAsync(now - EventRetention, ct).ConfigureAwait(false);
        }
    }
}
