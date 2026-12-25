using System.Text.Json;
using Watchpoint.Audit.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using KernelMessage = Watchpoint.Kernel.Text.Message;

namespace Watchpoint.Integrations.Internal.Connections;

/// <summary>
/// Bulk upgrades and requests that wait for a second person (IRT §11). A batch is moved on by whichever node looks first: every
/// move is a compare-and-swap on the stored batch, so none is made twice.
/// </summary>
internal sealed partial class ConnectionManager
{
    private const int MaxBatch = 500;

    private static readonly TimeSpan _requestLifetime = TimeSpan.FromHours(24);

    private readonly IUpgradeBatchRepository? _batches;
    private readonly SemaphoreSlim _batchGate = new(1, 1);
    private ITimer? _batchTimer;

    public async Task<Result<UpgradeBatch>> CreateBatchAsync(SemVersion toVersion, IReadOnlyList<ConnectionId> connections, ConnectionId? canary,
        IReadOnlyDictionary<string, string> secretValues, ChangeContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(toVersion);
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(secretValues);
        ArgumentNullException.ThrowIfNull(ctx);
        if (_batches is null || _upgrades is null || ctx.Actor is not { } actor)
        {
            return Unavailable();
        }

        await LoadAsync(ct).ConfigureAwait(false);
        var ids = connections.Distinct().ToList();
        if (ids.Count == 0 || ids.Count > MaxBatch || ids.Count != connections.Count)
        {
            return CommonErrors.ValidationFailed([CommonErrors.OutOfRangeAt("/connectionIds", 1, MaxBatch)]);
        }

        if (secretValues.Count > 0 && ids.Count > 1)
        {
            // Secrets belong to one connection: those that need new ones are upgraded one by one.
            return CommonErrors.ValidationFailed([CommonErrors.OutOfRangeAt("/secrets", 0, 0)]);
        }

        var checkedAll = await CheckAllAsync(toVersion, ids, secretValues, actor, ct).ConfigureAwait(false);
        if (!checkedAll.IsSuccess)
        {
            return checkedAll.Error;
        }

        var connected = await ConnectedAsync(ids, ct).ConfigureAwait(false);

        var first = canary ?? ids.FirstOrDefault(connected.Contains);
        if (ids.Count > 1 && (first == default || !ids.Contains(first) || !connected.Contains(first)))
        {
            // A version tried on a connection that is down proves nothing.
            return Error.Unprocessable(IntegrationErrors.UpgradeCanaryNotConnected, ("connection", first.Value.ToString("D")));
        }

        if (ids.Count > 1)
        {
            ids.Remove(first);
            ids.Insert(0, first);
        }

        var secrets = new Dictionary<string, Guid>(StringComparer.Ordinal);
        if (secretValues.Count > 0)
        {
            var current = _runtimes[ids[0]].Connection;
            var schema = _packages.GetSettingsSchema(current.PackageId, toVersion, current.ServerType).Value;
            if (!(await StoreSecretsAsync(ids[0], schema, secretValues, ct).ConfigureAwait(false)).TryGetValue(out var stored, out var refused))
            {
                return refused;
            }

            secrets = stored.ToDictionary(s => s.Key, s => s.Value.Value, StringComparer.Ordinal);
        }

        var approval = _policy is { RequiresApproval: true };
        var now = _time.GetUtcNow();
        var batch = new BatchRun(Guid.CreateVersion7(), _runtimes[ids[0]].Connection.PackageId, toVersion, approval ? UpgradeBatchStatus.AwaitingApproval : UpgradeBatchStatus.Running,
            [.. ids.Select(i => new BatchItem(i.Value, UpgradeItemStatus.Pending)
            {
                WasConnected = !approval && connected.Contains(i),
                Secrets = secrets,
                Requested = approval && Validate(_runtimes[i].Connection, toVersion, secretValues).TryGetValue(out var asked, out _) ? asked.Settings.GetRawText() : null,
            })],
            actor, now)
        {
            ExpiresAt = approval ? now + _requestLifetime : null,
            // Who is up counts from when the batch runs: a request can wait a day.
            Neighbours = approval ? [] : await NeighboursAsync(ids, ct).ConfigureAwait(false),
        };
        var inserted = false;
        try
        {
            await _batches.InsertBatchAsync(batch, ct).ConfigureAwait(false);
            inserted = true;
        }
        finally
        {
            if (!inserted)
            {
                await DeleteSecretsAsync(ids[0], secrets.Values.Select(SecretId.From)).ConfigureAwait(false);
            }
        }

        if (approval)
        {
            await AuditBatchAsync("config.approvalRequested", batch, actor, null).ConfigureAwait(false);
        }
        else
        {
            Observe(StepBatchesAsync(_shutdown.Token), default, "upgrade batches");
        }

        return batch.ToBatch();
    }

    public async Task<Result<UpgradeBatch>> ApproveBatchAsync(Guid id, ChangeContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (!(await WaitingAsync(id, ctx, ct).ConfigureAwait(false)).TryGetValue(out var batch, out var error))
        {
            return error;
        }

        // It is the requester's upgrade: they still need the right to it, and it is checked again as it stands now.
        var items = batch.Items.Select(i => ConnectionId.From(i.Connection)).ToList();
        var given = batch.Items[0].Secrets.Keys.ToDictionary(k => k, _ => "stored", StringComparer.Ordinal);
        var checkedAll = await CheckAllAsync(batch.To, items, given, batch.RequestedBy, ct).ConfigureAwait(false);
        if (!checkedAll.IsSuccess)
        {
            return checkedAll.Error;
        }

        var connected = await ConnectedAsync(items, ct).ConfigureAwait(false);
        if (items.Count > 1 && !connected.Contains(items[0]))
        {
            // The request stays open: it can be approved once the canary is back.
            return Error.Unprocessable(IntegrationErrors.UpgradeCanaryNotConnected, ("connection", items[0].Value.ToString("D")));
        }

        var approved = await _batches!.TryUpdateBatchAsync(batch with
        {
            Status = UpgradeBatchStatus.Running,
            ApprovedBy = ctx.Actor,
            Items = [.. batch.Items.Select(i => i with { WasConnected = connected.Contains(ConnectionId.From(i.Connection)) })],
            Neighbours = await NeighboursAsync(items, ct).ConfigureAwait(false),
        }, ct).ConfigureAwait(false);
        if (approved is null)
        {
            return NotOpen(batch);
        }

        await AuditBatchAsync("config.approved", approved, ctx.Actor!.Value, null).ConfigureAwait(false);
        Observe(StepBatchesAsync(_shutdown.Token), default, "upgrade batches");
        return approved.ToBatch();
    }

    public async Task<Result> RejectBatchAsync(Guid id, string? reason, ChangeContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (!(await WaitingAsync(id, ctx, ct).ConfigureAwait(false)).TryGetValue(out var batch, out var error))
        {
            return error;
        }

        var rejected = await _batches!.TryUpdateBatchAsync(batch with
        {
            Status = UpgradeBatchStatus.Rejected,
            Reason = KernelMessage.Of("irt.upgrade.rejected", ("reason", reason ?? string.Empty)),
            FinishedAt = _time.GetUtcNow(),
        }, ct).ConfigureAwait(false);
        if (rejected is null)
        {
            return NotOpen(batch);
        }

        await AuditBatchAsync("config.rejected", rejected, ctx.Actor!.Value, reason).ConfigureAwait(false);
        await DeleteBatchSecretsAsync(rejected, ct).ConfigureAwait(false);
        return Result.Success();
    }

    public async Task<Result> CancelBatchAsync(Guid id, ChangeContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        while (true)
        {
            if (_batches is null || await _batches.GetBatchRunAsync(id, ct).ConfigureAwait(false) is not { } batch)
            {
                return Error.NotFound(IntegrationErrors.UpgradeBatchNotFound, ("batch", id.ToString("D")));
            }

            if (batch.FinishedAt is not null)
            {
                return NotOpen(batch);
            }

            foreach (var item in batch.Items)
            {
                if (!await MayAsync(ctx.Actor, ConnectionId.From(item.Connection), UpgradeRight.Start, ct).ConfigureAwait(false))
                {
                    return Error.Forbidden("common.forbidden");
                }
            }

            var underWay = batch.Items.Any(i => i.Status == UpgradeItemStatus.Running);
            var next = underWay
                ? batch with { CancelRequested = true }
                : batch with { CancelRequested = true, Status = UpgradeBatchStatus.Cancelled, FinishedAt = _time.GetUtcNow() };
            if (await _batches.TryUpdateBatchAsync(next, ct).ConfigureAwait(false) is { } cancelled)
            {
                await AuditBatchAsync("integrations.connectionUpgradeCancelled", cancelled, ctx.Actor, null).ConfigureAwait(false);
                await DeleteBatchSecretsAsync(cancelled, ct).ConfigureAwait(false);
                return Result.Success();
            }
        }
    }

    public async Task<UpgradeBatch?> GetBatchAsync(Guid id, CancellationToken ct) =>
        _batches is null ? null : (await _batches.GetBatchRunAsync(id, ct).ConfigureAwait(false))?.ToBatch();

    public async Task<IReadOnlyList<UpgradeBatch>> ListBatchesAsync(UpgradeBatchStatus? status, CancellationToken ct) =>
        _batches is null ? [] : [.. (await _batches.ListBatchRunsAsync(status, ct).ConfigureAwait(false)).Select(b => b.ToBatch())];

    public async Task<IReadOnlyList<UpgradeBatch>> ListApprovableAsync(UserId user, CancellationToken ct)
    {
        await LoadAsync(ct).ConfigureAwait(false);
        var found = new List<UpgradeBatch>();
        foreach (var batch in await ListBatchesAsync(UpgradeBatchStatus.AwaitingApproval, ct).ConfigureAwait(false))
        {
            foreach (var item in batch.Items)
            {
                if (await MayAsync(user, item.Connection, UpgradeRight.Approve, ct).ConfigureAwait(false))
                {
                    found.Add(batch);
                    break;
                }
            }
        }

        return found;
    }

    public async Task<IReadOnlyList<UpgradeChange>> GetChangesAsync(Guid id, UserId user, CancellationToken ct)
    {
        await LoadAsync(ct).ConfigureAwait(false);
        if (_batches is null || await _batches.GetBatchRunAsync(id, ct).ConfigureAwait(false) is not { FinishedAt: null } batch)
        {
            return [];
        }

        var changes = new List<UpgradeChange>();
        foreach (var item in batch.Items.Where(i => i.Status == UpgradeItemStatus.Pending))
        {
            var connection = ConnectionId.From(item.Connection);
            if (!_runtimes.TryGetValue(connection, out var runtime)
                || !(await MayAsync(user, connection, UpgradeRight.View, ct).ConfigureAwait(false)
                    || await MayAsync(user, connection, UpgradeRight.Approve, ct).ConfigureAwait(false)))
            {
                continue;
            }

            var current = runtime.Connection;
            var given = Present(item.Secrets.Keys);
            var checkedNow = Validate(current, batch.To, given);
            JsonElement? next = checkedNow.IsSuccess ? checkedNow.Value.Settings : null;
            var differs = item.Requested is { } asked && (next is not { } now || !JsonElement.DeepEquals(now, JsonElement.Parse(asked)));
            changes.Add(new UpgradeChange(connection, current.Name, current.PackageId.ToString(), current.ServerType, current.Settings, next, checkedNow.IsSuccess ? null : ProblemCode(checkedNow.Error),
                [.. item.Secrets.Keys.Order(StringComparer.Ordinal)], differs));
        }

        return changes;
    }

    private static string ProblemCode(Error error) => error.FieldErrors.Count > 0 ? error.FieldErrors[0].Code.Value : error.Code.Value;

    private static Error NotOpen(BatchRun batch) =>
        Error.Conflict(IntegrationErrors.UpgradeBatchNotOpen, ("batch", batch.Id.ToString("D")), ("status", JsonNamingPolicy.CamelCase.ConvertName(batch.Status.ToString())));

    /// <summary>A request that <paramref name="ctx"/>'s person may answer: waiting, not theirs, and theirs to approve for every connection.</summary>
    private async Task<Result<BatchRun>> WaitingAsync(Guid id, ChangeContext ctx, CancellationToken ct)
    {
        await LoadAsync(ct).ConfigureAwait(false);
        if (_batches is null || await _batches.GetBatchRunAsync(id, ct).ConfigureAwait(false) is not { } batch)
        {
            return Error.NotFound(IntegrationErrors.UpgradeBatchNotFound, ("batch", id.ToString("D")));
        }

        if (batch.Status != UpgradeBatchStatus.AwaitingApproval || batch.ExpiresAt <= _time.GetUtcNow())
        {
            return NotOpen(batch);
        }

        if (ctx.Actor == batch.RequestedBy)
        {
            return Error.Forbidden(IntegrationErrors.ApprovalSelfForbidden);
        }

        foreach (var item in batch.Items)
        {
            if (!await MayAsync(ctx.Actor, ConnectionId.From(item.Connection), UpgradeRight.Approve, ct).ConfigureAwait(false))
            {
                return Error.Forbidden("common.forbidden");
            }
        }

        return batch;
    }

    /// <summary>Every connection of a batch, before anything starts: rights, one package, not already in an upgrade, and the upgrade itself.</summary>
    private async Task<Result> CheckAllAsync(SemVersion toVersion, List<ConnectionId> ids, IReadOnlyDictionary<string, string> secretValues, UserId requester,
        CancellationToken ct)
    {
        var fields = new List<FieldError>();
        PackageId? package = null;
        for (var i = 0; i < ids.Count; i++)
        {
            var id = ids[i];
            if (!_runtimes.TryGetValue(id, out var runtime))
            {
                return IntegrationErrors.ConnectionNotFoundError(id);
            }

            if (!await MayAsync(requester, id, UpgradeRight.Start, ct).ConfigureAwait(false))
            {
                return Error.Forbidden("common.forbidden");
            }

            var current = runtime.Connection;
            if ((package ??= current.PackageId) != current.PackageId)
            {
                return Error.Unprocessable(IntegrationErrors.UpgradeMixedPackages);
            }

            if (await UpgradingAsync(id, ct).ConfigureAwait(false) is { } busy)
            {
                return busy;
            }

            if (!current.Enabled)
            {
                return IntegrationErrors.NotRunning(id, ConnectionColumns.StateText(runtime.Status.State));
            }

            if (!Validate(current, toVersion, secretValues).TryGetValue(out _, out var invalid))
            {
                if (ids.Count == 1)
                {
                    return invalid;
                }

                var path = "/connectionIds/" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                fields.AddRange(invalid.FieldErrors.Count > 0
                    ? invalid.FieldErrors.Select(e => e with { Path = path + e.Path })
                    : [FieldError.Create(path, invalid.Code)]);
            }
        }

        return fields.Count > 0 ? CommonErrors.ValidationFailed(fields) : Result.Success();
    }

    /// <summary>The connections that share an isolated host of the package with the batch and are connected: a host restarted for one touches them.</summary>
    private async Task<List<Guid>> NeighboursAsync(List<ConnectionId> ids, CancellationToken ct)
    {
        var batch = ids.Select(i => _runtimes[i].Connection).ToList();
        if (batch.All(c => c.HostMode != HostMode.Isolated))
        {
            return [];
        }

        var neighbours = new List<Guid>();
        foreach (var other in List().Where(c => c.HostMode == HostMode.Isolated && c.PackageId == batch[0].PackageId && !ids.Contains(c.Id)))
        {
            if (await IsConnectedAsync(other.Id, ct).ConfigureAwait(false))
            {
                neighbours.Add(other.Id.Value);
            }
        }

        return neighbours;
    }

    private async Task<HashSet<ConnectionId>> ConnectedAsync(IEnumerable<ConnectionId> ids, CancellationToken ct)
    {
        var connected = new HashSet<ConnectionId>();
        foreach (var id in ids)
        {
            if (await IsConnectedAsync(id, ct).ConfigureAwait(false))
            {
                connected.Add(id);
            }
        }

        return connected;
    }

    /// <summary>Whether a connection is up: as this node runs it, or as the node that does last recorded it.</summary>
    private async Task<bool> IsConnectedAsync(ConnectionId id, CancellationToken ct)
    {
        ConnectionState state;
        if (!_ownership.IsClustered || _ownership.OwnsConnection(id))
        {
            state = GetStatus(id).State;
        }
        else
        {
            // Its newest event, however old: a state that has not changed for months has no younger one.
            if (await _repository.GetLastEventAsync(id, ct).ConfigureAwait(false) is not { } last)
            {
                return false;
            }

            state = last.State;
        }

        return state is ConnectionState.Connected or ConnectionState.Degraded;
    }

    /// <summary>Moves every open batch as far as it can go now.</summary>
    internal async Task StepBatchesAsync(CancellationToken ct)
    {
        if (_batches is null || !await _batchGate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var open = await _batches.ListOpenBatchesAsync(ct).ConfigureAwait(false);

            // Only the oldest running batch of a package moves: two would touch the same isolated host side by side.
            var leading = open.Where(b => b.Status == UpgradeBatchStatus.Running && b.FinishedAt is null)
                .GroupBy(b => b.Package).Select(g => g.OrderBy(b => b.RequestedAt).ThenBy(b => b.Id).First().Id).ToHashSet();
            foreach (var batch in open)
            {
                try
                {
                    await MoveAsync(batch, leading.Contains(batch.Id), ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    IntegrationLog.UpgradeBatchStalled(_logger, ex, batch.Id);
                }
            }
        }
        finally
        {
            _batchGate.Release();
        }
    }

    private async Task MoveAsync(BatchRun batch, bool leads, CancellationToken ct)
    {
        if (batch.SecretsPending)
        {
            await DeleteBatchSecretsAsync(batch, ct).ConfigureAwait(false);
        }
        else if (batch.Status == UpgradeBatchStatus.AwaitingApproval && batch.ExpiresAt <= _time.GetUtcNow())
        {
            if (await _batches!.TryUpdateBatchAsync(batch with { Status = UpgradeBatchStatus.Expired, FinishedAt = _time.GetUtcNow() }, ct).ConfigureAwait(false) is { } expired)
            {
                await DeleteBatchSecretsAsync(expired, ct).ConfigureAwait(false);
            }
        }
        else if (batch.Status == UpgradeBatchStatus.Running && leads)
        {
            await StepAsync(batch, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Whether a connection of the package is being upgraded, by hand or by another batch.</summary>
    private async Task<bool> UpgradeUnderWayAsync(PackageId package, CancellationToken ct) =>
        (await _upgrades!.ListOpenAsync(ct).ConfigureAwait(false)).Any(r => _runtimes.TryGetValue(r.Connection, out var runtime) && runtime.Connection.PackageId == package);

    private async Task StepAsync(BatchRun batch, CancellationToken ct)
    {
        var index = 0;
        while (index < batch.Items.Count && batch.Items[index].Status == UpgradeItemStatus.Upgraded)
        {
            index++;
        }

        var now = _time.GetUtcNow();
        if (index == batch.Items.Count)
        {
            await EndAsync(batch, UpgradeBatchStatus.Completed, null, null, ct).ConfigureAwait(false);
            return;
        }

        var item = batch.Items[index];
        var id = ConnectionId.From(item.Connection);
        if (item.Status == UpgradeItemStatus.Running)
        {
            var run = await _upgrades!.GetLatestAsync(id, ct).ConfigureAwait(false);
            if (run is null || run.Id != item.Run)
            {
                // The node stopped between naming the upgrade and recording it.
                await StartItemAsync(batch, index, ct).ConfigureAwait(false);
            }
            else if (run.Phase == UpgradePhase.Upgraded)
            {
                // A fault that shows after minutes must not reach the last connection: the trial window passes before the next.
                await _batches!.TryUpdateBatchAsync(With(batch, index, item with { Status = UpgradeItemStatus.Upgraded }) with { NextAt = now + _options.UpgradeHealthWindow }, ct)
                    .ConfigureAwait(false);
            }
            else if (run.FinishedAt is not null)
            {
                await EndAsync(With(batch, index, item with { Status = UpgradeItemStatus.Failed }), UpgradeBatchStatus.Stopped, id, run.Reason, ct).ConfigureAwait(false);
            }

            return;
        }

        if (batch.CancelRequested)
        {
            await EndAsync(batch, UpgradeBatchStatus.Cancelled, null, null, ct).ConfigureAwait(false);
            return;
        }

        if ((index > 0 && batch.NextAt > now) || await UpgradeUnderWayAsync(batch.Package, ct).ConfigureAwait(false))
        {
            return;
        }

        if (index > 0)
        {
            // Only those that were up before: one that was down already says nothing about the version.
            var watched = batch.Items.Take(index).Where(i => i.WasConnected).Select(i => i.Connection).Concat(batch.Neighbours);
            foreach (var other in watched)
            {
                if (!await IsConnectedAsync(ConnectionId.From(other), ct).ConfigureAwait(false))
                {
                    await EndAsync(batch, UpgradeBatchStatus.Stopped, ConnectionId.From(other), Reason("connectionLost"), ct).ConfigureAwait(false);
                    return;
                }
            }
        }

        if (!await MayAsync(batch.RequestedBy, id, UpgradeRight.Start, ct).ConfigureAwait(false))
        {
            await EndAsync(batch, UpgradeBatchStatus.Stopped, id, Reason("rightLost"), ct).ConfigureAwait(false);
            return;
        }

        var named = With(batch, index, item with { Status = UpgradeItemStatus.Running, Run = Guid.CreateVersion7() });
        if (await _batches!.TryUpdateBatchAsync(named, ct).ConfigureAwait(false) is { } claimed)
        {
            await StartItemAsync(claimed, index, ct).ConfigureAwait(false);
        }
    }

    private async Task StartItemAsync(BatchRun batch, int index, CancellationToken ct)
    {
        var item = batch.Items[index];
        var id = ConnectionId.From(item.Connection);
        var secrets = item.Secrets.ToDictionary(s => s.Key, s => SecretId.From(s.Value), StringComparer.Ordinal);
        var started = await StartRunAsync(item.Run!.Value, id, batch.To, new Dictionary<string, string>(), secrets, batch.RequestedBy, "upgradeBatch", ct)
            .ConfigureAwait(false);
        if (started.IsSuccess)
        {
            // The upgrade holds the secrets now.
            if (secrets.Count > 0)
            {
                await _batches!.TryUpdateBatchAsync(With(batch, index, item with { Secrets = [] }), ct).ConfigureAwait(false);
            }

            return;
        }

        if (await _upgrades!.GetLatestAsync(id, ct).ConfigureAwait(false) is { } run && run.Id == item.Run)
        {
            return;
        }

        await EndAsync(With(batch, index, item with { Status = UpgradeItemStatus.Failed }), UpgradeBatchStatus.Stopped, id, KernelMessage.Of(started.Error.Code.Value), ct)
            .ConfigureAwait(false);
    }

    private static BatchRun With(BatchRun batch, int index, BatchItem item) =>
        batch with { Items = [.. batch.Items.Select((existing, i) => i == index ? item : existing)] };

    private async Task EndAsync(BatchRun batch, UpgradeBatchStatus status, ConnectionId? stoppedAt, KernelMessage? reason, CancellationToken ct)
    {
        var ended = batch with { Status = status, StoppedAt = stoppedAt?.Value, Reason = reason, NextAt = null, FinishedAt = _time.GetUtcNow() };
        if (await _batches!.TryUpdateBatchAsync(ended, ct).ConfigureAwait(false) is { } saved)
        {
            if (status == UpgradeBatchStatus.Stopped)
            {
                var at = stoppedAt?.Value.ToString("D") ?? string.Empty;
                IntegrationLog.UpgradeBatchStopped(_logger, batch.Id, at, reason?.Key ?? string.Empty);
            }

            await DeleteBatchSecretsAsync(saved, ct).ConfigureAwait(false);
        }
    }

    private async Task DeleteBatchSecretsAsync(BatchRun batch, CancellationToken ct)
    {
        if (!batch.SecretsPending)
        {
            return;
        }

        var items = batch.Items.ToList();
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].Secrets.Count == 0)
            {
                continue;
            }

            var id = ConnectionId.From(items[i].Connection);
            var used = (await _repository.GetAsync(id, ct).ConfigureAwait(false))?.Secrets.Values.ToHashSet() ?? [];
            if (await DeleteSecretsAsync(id, items[i].Secrets.Values.Select(SecretId.From).Where(s => !used.Contains(s))).ConfigureAwait(false))
            {
                items[i] = items[i] with { Secrets = [] };
            }
        }

        await _batches!.TryUpdateBatchAsync(batch with { Items = items }, ct).ConfigureAwait(false);
    }

    private async Task AuditBatchAsync(string action, BatchRun batch, UserId? actor, string? reason)
    {
        if (_audit is null)
        {
            return;
        }

        var details = JsonSerializer.SerializeToElement(new
        {
            batchId = batch.Id,
            to = batch.To.ToString(),
            objectCount = batch.Items.Count,
            requestedBy = batch.RequestedBy.Value,
            requestedAt = batch.RequestedAt,
            approvedBy = batch.ApprovedBy?.Value,
        });
        var objects = batch.Items.Select(i => new AuditObjectRef("connection", i.Connection, Runtime(ConnectionId.From(i.Connection))?.Connection.Name.Default)).ToList();
        await _audit.WriteAsync(new AuditRecord(new AuditAction(action), AuditOutcome.Success,
            actor is { } user ? AuditActor.User(user.Value, user.Value.ToString("D")) : AuditActor.System("upgradeBatch"), objects, reason, details), CancellationToken.None)
            .ConfigureAwait(false);
    }
}
