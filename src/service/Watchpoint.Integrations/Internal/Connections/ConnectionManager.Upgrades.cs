using System.Collections.Concurrent;
using System.Text.Json;
using Watchpoint.Audit.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Integrations.Internal.Upgrades;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using KernelMessage = Watchpoint.Kernel.Text.Message;

namespace Watchpoint.Integrations.Internal.Connections;

/// <summary>Package upgrades of connections (IRT §11).</summary>
internal sealed partial class ConnectionManager
{
    public Result<UpgradePreview> Check(ConnectionId id, SemVersion toVersion, IReadOnlyDictionary<string, string> secretValues)
    {
        ArgumentNullException.ThrowIfNull(toVersion);
        ArgumentNullException.ThrowIfNull(secretValues);
        return Get(id).TryGetValue(out var current, out var missing) ? Validate(current, toVersion, secretValues) : missing;
    }

    private Result<UpgradePreview> Validate(Connection current, SemVersion toVersion, IReadOnlyDictionary<string, string> secretValues)
    {
        if (current.PackageVersion == toVersion)
        {
            return Error.Unprocessable(IntegrationErrors.UpgradeSameVersion, ("version", toVersion.ToString()));
        }

        if (!ResolvePackage(current.PackageId, toVersion).TryGetValue(out var target, out var error))
        {
            return error;
        }

        var fields = new List<FieldError>();
        var schema = CheckConnector(target, current.ServerType, fields);
        if (schema is null)
        {
            return CommonErrors.ValidationFailed(fields);
        }

        if (CheckHostMode(target, current.HostMode) is { } refused)
        {
            return refused;
        }

        if (!_packages.GetSettingsMigrations(target.Id, toVersion, current.ServerType).TryGetValue(out var migrations, out error)
            || !SettingsMigrator.Migrate(migrations, current.Settings, current.PackageVersion, toVersion).TryGetValue(out var settings, out error))
        {
            return error;
        }

        CheckSettings(schema, settings, fields);
        // Unknown names among what is given; a required field must be stored already or be given. A field the version no
        // longer declares stays stored: going back needs it.
        CheckSecrets(schema, secretValues, creating: false, fields);
        foreach (var field in schema.Secrets.Where(s => s.Required && !current.Secrets.ContainsKey(s.Id) && !secretValues.ContainsKey(s.Id)))
        {
            fields.Add(FieldError.Create("/secrets/" + field.Id, ErrorCode.FromTrusted(IntegrationErrors.SecretRequired)));
        }

        return fields.Count > 0 ? CommonErrors.ValidationFailed(fields) : new UpgradePreview(current.PackageVersion, toVersion, settings);
    }

    private SemVersion? AvailableUpdate(Connection connection) =>
        _packages.List()
            .Where(p => p.Id == connection.PackageId && p.State == PackageState.Active && p.Version > connection.PackageVersion
                && p.Connectors.Any(c => c.ServerType == connection.ServerType))
            .Max(p => p.Version);

    // ---- The upgrade itself ----

    /// <summary>A third start of a version on trial means it takes the node down with it.</summary>
    private const int MaxTrialStarts = 2;

    private static readonly TimeSpan _upgradeRetry = TimeSpan.FromSeconds(5);

    private readonly IConnectionUpgradeRepository? _upgrades;
    private readonly IUpgradePolicy? _policy;
    private readonly IConnectionStoreRepository _storeRepository;

    /// <summary>The upgrades this node knows are under way, with the driver of those it runs.</summary>
    private readonly ConcurrentDictionary<ConnectionId, ActiveUpgrade> _active = new();

    private sealed class ActiveUpgrade(UpgradeRun run)
    {
        public UpgradeRun Run { get; set; } = run;

        public CancellationTokenSource? Driving { get; set; }

        public Task Driver { get; set; } = Task.CompletedTask;

        /// <summary>Gets or sets a value indicating whether this node counted its start of the trial.</summary>
        public bool Counted { get; set; }

        /// <summary>What the driver waits for next, set just before it waits: the runtime, a cancel or the clock; the newest state is judged by then.</summary>
        public volatile Task[]? Awaited;

        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public async Task<Result<ConnectionUpgrade>> StartUpgradeAsync(ConnectionId id, SemVersion toVersion, IReadOnlyDictionary<string, string> secretValues,
        ChangeContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(toVersion);
        ArgumentNullException.ThrowIfNull(secretValues);
        ArgumentNullException.ThrowIfNull(ctx);
        if (_policy is { RequiresApproval: true })
        {
            return Error.Unprocessable(IntegrationErrors.UpgradeApprovalRequired, ("connection", id.Value.ToString("D")));
        }

        if (!await MayAsync(ctx.Actor, id, UpgradeRight.Start, ct).ConfigureAwait(false))
        {
            return Error.Forbidden("common.forbidden");
        }

        return await StartRunAsync(Guid.CreateVersion7(), id, toVersion, secretValues, null, ctx.Actor, ctx.Origin, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Records an upgrade under <paramref name="runId"/> and drives it. Its secrets are given plain (stored here) or are already
    /// in the vault (<paramref name="stored"/>, of an approved request).
    /// </summary>
    private async Task<Result<ConnectionUpgrade>> StartRunAsync(Guid runId, ConnectionId id, SemVersion toVersion, IReadOnlyDictionary<string, string> secretValues,
        IReadOnlyDictionary<string, SecretId>? stored, UserId? actor, string origin, CancellationToken ct)
    {
        if (_upgrades is null)
        {
            return Unavailable();
        }

        UpgradeRun? started = null;
        var result = await WithConnectionAsync(id, async runtime =>
        {
            if (await UpgradingAsync(id, ct).ConfigureAwait(false) is { } busy)
            {
                return busy;
            }

            var current = runtime.Connection;
            if (!current.Enabled)
            {
                return IntegrationErrors.NotRunning(id, ConnectionColumns.StateText(runtime.Status.State));
            }

            var given = stored is null ? secretValues : Present(stored.Keys);
            if (!Validate(current, toVersion, given).TryGetValue(out _, out var invalid))
            {
                return invalid;
            }

            var secrets = new Dictionary<string, SecretId>(stored ?? new Dictionary<string, SecretId>(), StringComparer.Ordinal);
            if (stored is null && secretValues.Count > 0)
            {
                var schema = _packages.GetSettingsSchema(current.PackageId, toVersion, current.ServerType).Value;
                if (!(await StoreSecretsAsync(id, schema, secretValues, ct).ConfigureAwait(false)).TryGetValue(out secrets, out var refused))
                {
                    return refused;
                }
            }

            var run = new UpgradeRun(runId, id, current.PackageVersion, toVersion, UpgradePhase.Requested, _time.GetUtcNow())
            {
                StartedBy = actor,
                NewSecrets = secrets,
            };
            var inserted = false;
            try
            {
                inserted = await _upgrades.TryInsertAsync(run, ct).ConfigureAwait(false);
            }
            finally
            {
                // Secrets of an approved request stay with the request, which tries again or deletes them.
                if (!inserted && stored is null)
                {
                    await DeleteSecretsAsync(id, secrets.Values).ConfigureAwait(false);
                }
            }

            if (!inserted)
            {
                return InProgress(id);
            }

            started = run;
            _active[id] = new ActiveUpgrade(run);
            await runtime.SetUpgradingAsync(true).ConfigureAwait(false);
            return Result.Success();
        }, ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return result.Error;
        }

        var (from, to, who) = (started!.From.ToString(), toVersion.ToString(), actor?.Value.ToString("D") ?? origin);
        IntegrationLog.UpgradeStarted(_logger, id.Value, from, to, who);
        await AuditAsync("integrations.connectionUpgradeStarted", AuditOutcome.Success, started, actor, origin).ConfigureAwait(false);
        DriveOpenUpgrades();
        return started.ToUpgrade();
    }

    private static Error Unavailable() => Error.Create(ErrorKind.Unavailable, CommonErrorCodes.Unavailable.Value, ("service", "integrations.upgrade"));

    private static Dictionary<string, string> Present(IEnumerable<string> fields) => fields.ToDictionary(k => k, _ => "stored", StringComparer.Ordinal);

    private async ValueTask<bool> MayAsync(UserId? user, ConnectionId id, UpgradeRight right, CancellationToken ct) =>
        _policy is null || (user is { } who && await _policy.IsAllowedAsync(who, id, right, ct).ConfigureAwait(false));

    public async Task<Result> CancelUpgradeAsync(ConnectionId id, ChangeContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        await LoadAsync(ct).ConfigureAwait(false);
        if (!_runtimes.ContainsKey(id))
        {
            return IntegrationErrors.ConnectionNotFoundError(id);
        }

        var run = _upgrades is null ? null : await _upgrades.GetLatestAsync(id, ct).ConfigureAwait(false);
        while (run is { FinishedAt: null })
        {
            if (await _upgrades!.TryUpdateAsync(run with { CancelRequested = true }, ct).ConfigureAwait(false) is not null)
            {
                if (_active.TryGetValue(id, out var active))
                {
                    active.Cancelled.TrySetResult();
                }

                await AuditAsync("integrations.connectionUpgradeCancelled", AuditOutcome.Success, run, ctx.Actor, ctx.Origin).ConfigureAwait(false);
                return Result.Success();
            }

            run = await _upgrades.GetLatestAsync(id, ct).ConfigureAwait(false);
        }

        return Error.Unprocessable(IntegrationErrors.UpgradeNotInProgress, ("connection", id.Value.ToString("D")));
    }

    public async Task<ConnectionUpgrade?> GetUpgradeAsync(ConnectionId id, CancellationToken ct) =>
        _upgrades is null ? null : (await _upgrades.GetLatestAsync(id, ct).ConfigureAwait(false))?.ToUpgrade();

    private static Error InProgress(ConnectionId id) => Error.Conflict(IntegrationErrors.UpgradeInProgress, ("connection", id.Value.ToString("D")));

    /// <summary>The refusal of a change while the connection is upgraded, else <see langword="null"/>.</summary>
    private async Task<Error?> UpgradingAsync(ConnectionId id, CancellationToken ct) =>
        _upgrades is not null && await _upgrades.GetLatestAsync(id, ct).ConfigureAwait(false) is { FinishedAt: null } ? InProgress(id) : null;

    private bool IsUpgradeVersion(PackageId id, SemVersion version) =>
        _active.Values.Any(a => (a.Run.From == version || a.Run.To == version) && _runtimes.TryGetValue(a.Run.Connection, out var r) && r.Connection.PackageId == id);

    public bool IsRollbackTarget(PackageId id, SemVersion version) =>
        _active.Values.Any(a => a.Run.From == version && _runtimes.TryGetValue(a.Run.Connection, out var r) && r.Connection.PackageId == id);

    /// <summary>At load: the upgrades that did not end hold their connectors until a driver takes them up.</summary>
    private async Task LoadUpgradesAsync(CancellationToken ct)
    {
        if (_upgrades is null)
        {
            return;
        }

        foreach (var run in await _upgrades.ListOpenAsync(ct).ConfigureAwait(false))
        {
            if (_runtimes.TryGetValue(run.Connection, out var runtime))
            {
                _active[run.Connection] = new ActiveUpgrade(run);
                runtime.InitializeUpgrade(held: run.Phase != UpgradePhase.Requested);
            }
        }
    }

    /// <summary>A connection gained: its upgrade, begun elsewhere, holds the connector before this node may start it.</summary>
    private async Task TakeUpUpgradeAsync(ConnectionId id)
    {
        try
        {
            if (_upgrades is not null && await _upgrades.GetLatestAsync(id, _following.Token).ConfigureAwait(false) is { FinishedAt: null } run
                && _runtimes.TryGetValue(id, out var runtime))
            {
                _active[id] = new ActiveUpgrade(run);
                await runtime.SetUpgradingAsync(true).ConfigureAwait(false);
                if (run.Phase != UpgradePhase.Requested)
                {
                    await runtime.SuspendAsync(drain: false).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (!_following.IsCancellationRequested)
        {
            IntegrationLog.UpgradeStalled(_logger, ex, id.Value);
        }
    }

    /// <summary>In a cluster: upgrades asked, cancelled or ended on other nodes.</summary>
    private async Task FollowUpgradesAsync(CancellationToken ct)
    {
        if (_upgrades is null)
        {
            return;
        }

        var open = (await _upgrades.ListOpenAsync(ct).ConfigureAwait(false)).ToDictionary(r => r.Connection);
        foreach (var (id, run) in open)
        {
            if (!_runtimes.TryGetValue(id, out var runtime))
            {
                continue;
            }

            var active = _active.GetOrAdd(id, _ => new ActiveUpgrade(run));
            if (run.CancelRequested)
            {
                active.Cancelled.TrySetResult();
            }

            if (active.Driving is null)
            {
                active.Run = run;
                await runtime.SetUpgradingAsync(true).ConfigureAwait(false);
            }
        }

        foreach (var (id, active) in _active)
        {
            if (!open.ContainsKey(id) && active.Driving is null && _runtimes.TryGetValue(id, out var runtime))
            {
                _active.TryRemove(id, out _);
                await runtime.SetUpgradingAsync(false).ConfigureAwait(false);
            }
        }

        DriveOpenUpgrades();
    }

    private void DriveOpenUpgrades()
    {
        if (!_activated)
        {
            return;
        }

        foreach (var (id, active) in _active)
        {
            lock (active)
            {
                if (active.Driving is null && (!_ownership.IsClustered || _ownership.OwnsConnection(id)))
                {
                    var driving = active.Driving = new CancellationTokenSource();
                    active.Driver = Task.Run(() => DriveAsync(id, active, driving.Token), CancellationToken.None);
                }
            }
        }
    }

    private void StopDriving(ConnectionId id)
    {
        if (_active.TryGetValue(id, out var active))
        {
            lock (active)
            {
                active.Driving?.Cancel();
                active.Driving = null;
                active.Counted = false;
            }
        }
    }

    private async Task StopUpgradesAsync()
    {
        var drivers = _active.Values.Select(a => a.Driver).ToArray();
        var trials = _active.Where(a => a.Value.Counted).Select(a => a.Key).ToList();
        foreach (var id in _active.Keys)
        {
            StopDriving(id);
        }

        await Task.WhenAll(drivers).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        // A planned stop is not the version taking the node down: the start it cuts short does not count.
        foreach (var id in trials)
        {
            try
            {
                await AmendAsync(id, run => run is { FinishedAt: null, Phase: UpgradePhase.Canary } && run.OrderlyStops < run.Starts
                    ? run with { OrderlyStops = run.OrderlyStops + 1 }
                    : null).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                IntegrationLog.UpgradeStalled(_logger, ex, id.Value);
            }
        }
    }

    /// <summary>
    /// Takes the upgrade from where its record says it stands to its end. Every step can be done again: the record and the
    /// connection row change together, and no version is started that the row does not name.
    /// </summary>
    private async Task DriveAsync(ConnectionId id, ActiveUpgrade active, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var run = await _upgrades!.GetLatestAsync(id, ct).ConfigureAwait(false);
                if (run is null || run.FinishedAt is not null || !_runtimes.TryGetValue(id, out var runtime))
                {
                    _active.TryRemove(id, out _);
                    return;
                }

                active.Run = run;
                await (run.Phase switch
                {
                    UpgradePhase.Requested => AcceptAsync(run, active, runtime, ct),
                    UpgradePhase.Switching => SwitchAsync(run, runtime, ct),
                    UpgradePhase.Canary => TryOutAsync(run, active, runtime, ct),
                    _ => RollBackAsync(run, runtime, ct),
                }).ConfigureAwait(false);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                IntegrationLog.UpgradeStalled(_logger, ex, id.Value);
                var retry = Task.Delay(_upgradeRetry, _time, ct);
                active.Awaited = [retry];
                await retry.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    /// <summary>How long an upgrade waits for its target version to reach the node that runs the connection.</summary>
    private static readonly TimeSpan _packageWait = TimeSpan.FromMinutes(10);

    /// <summary>The node that runs the connection checks again: what was asked may no longer hold.</summary>
    private async Task AcceptAsync(UpgradeRun run, ActiveUpgrade active, ConnectionRuntime runtime, CancellationToken ct)
    {
        var current = runtime.Connection;
        var given = Present(run.NewSecrets.Keys);

        // The node that was asked had the target version; this one may still be getting it. Asked before the check: it can arrive between the two.
        var absence = _packages.WhyNotActive(current.PackageId, run.To);
        var check = Validate(current, run.To, given);
        if (!run.CancelRequested && !check.IsSuccess && _time.GetUtcNow() - run.StartedAt < _packageWait
            && absence is { Reason: PackageAbsence.Fetching or PackageAbsence.Missing })
        {
            active.Awaited = [Task.Delay(_upgradeRetry, _time, ct), active.Cancelled.Task];
            await (await Task.WhenAny(active.Awaited).ConfigureAwait(false)).ConfigureAwait(false);
            return;
        }

        if (run.CancelRequested || !check.IsSuccess)
        {
            var reason = run.CancelRequested ? Reason("cancelled") : KernelMessage.Of(check.Error.Code.Value);
            var refused = await _upgrades!.TryUpdateAsync(Ended(run, UpgradePhase.Refused, reason, run.NewSecrets), ct).ConfigureAwait(false);
            if (refused is null)
            {
                return;
            }

            var refusedVersion = run.To.ToString();
            IntegrationLog.UpgradeRefused(_logger, run.Connection.Value, refusedVersion, reason.Key);
            await DeletePendingSecretsAsync(ct).ConfigureAwait(false);
            await AuditAsync("integrations.connectionUpgradeRefused", AuditOutcome.Failure, refused, run.StartedBy, "upgrade").ConfigureAwait(false);
            await FinishedAsync(runtime).ConfigureAwait(false);
            return;
        }

        await _upgrades!.TryUpdateAsync(run with
        {
            Phase = UpgradePhase.Switching,
            OldSettings = current.Settings,
            OldSecrets = current.Secrets,
            OldDegraded = runtime.Status.State == ConnectionState.Degraded,
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Stops the old version, then names the new one in the row.</summary>
    private async Task SwitchAsync(UpgradeRun run, ConnectionRuntime runtime, CancellationToken ct)
    {
        var clean = await runtime.SuspendAsync(drain: true).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var current = runtime.Connection;
        var given = Present(run.NewSecrets.Keys);
        var check = Validate(current, run.To, given);
        if (!clean || run.CancelRequested || !check.IsSuccess)
        {
            // The row still names the old version: going back is only ending the upgrade.
            var reason = !clean ? Reason("oldVersionHung") : run.CancelRequested ? Reason("cancelled") : KernelMessage.Of(check.Error.Code.Value);
            await _upgrades!.TryUpdateAsync(run with { Phase = UpgradePhase.RollingBack, Reason = reason }, ct).ConfigureAwait(false);
            return;
        }

        var secrets = new Dictionary<string, SecretId>(current.Secrets, StringComparer.Ordinal);
        foreach (var (field, secret) in run.NewSecrets)
        {
            secrets[field] = secret;
        }

        var store = await _storeRepository.LoadAsync(run.Connection, ct).ConfigureAwait(false);
        var next = current with { PackageVersion = run.To, Settings = check.Value.Settings, Secrets = secrets };
        var switched = await _upgrades!.TrySwitchAsync(next, current.Version, run with { Phase = UpgradePhase.Canary, Store = store }, ct).ConfigureAwait(false);
        if (switched is { } done)
        {
            await runtime.ReconfigureAsync(done.Connection, restart: false).ConfigureAwait(false);
        }
        else
        {
            await SyncAsync(run.Connection, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Whether the version on trial of <paramref name="id"/> was up with its inventory reconciled (for tests).</summary>
    internal bool TrialHealthy(ConnectionId id) => _runtimes.TryGetValue(id, out var runtime) && runtime.TrialHealthy;

    /// <summary>
    /// Gets a value indicating whether this node has something to do for the connection's upgrade before the clock or the
    /// runtime moves on (tests: their clock stands still until then).
    /// </summary>
    internal bool UpgradeWorking(ConnectionId id) =>
        _active.TryGetValue(id, out var active) && !active.Driver.IsCompleted && (active.Awaited is not { } awaited || awaited.Any(t => t.IsCompleted));

    /// <summary>Runs the new version until it has proved itself or failed to.</summary>
    private async Task TryOutAsync(UpgradeRun run, ActiveUpgrade active, ConnectionRuntime runtime, CancellationToken ct)
    {
        if (runtime.Connection.PackageVersion != run.To)
        {
            await SyncAsync(run.Connection, ct).ConfigureAwait(false);
        }

        if (!active.Counted)
        {
            // Counted before the start: a package that takes the node down is counted all the same.
            if (run.Starts - run.OrderlyStops >= MaxTrialStarts)
            {
                await _upgrades!.TryUpdateAsync(run with { Phase = UpgradePhase.RollingBack, Reason = Reason("startedTooOften") }, ct).ConfigureAwait(false);
                return;
            }

            if (await _upgrades!.TryUpdateAsync(run with { Starts = run.Starts + 1 }, ct).ConfigureAwait(false) is not { } counted)
            {
                return;
            }

            active.Counted = true;
            run = counted;
        }

        await runtime.ResumeAsync(runtime.Connection, canary: true).ConfigureAwait(false);
        var window = _time.GetUtcNow() + _options.UpgradeHealthWindow;
        DateTimeOffset? healthySince = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var moved = runtime.Moved;
            // Read before the state: set after it, it would make a version that has just become healthy look lost.
            var wasHealthy = runtime.TrialHealthy;
            var state = runtime.Status.State;
            var now = _time.GetUtcNow();
            var up = state == ConnectionState.Connected || (run.OldDegraded && state == ConnectionState.Degraded);
            var healthy = up && runtime.Described;
            if (up && !run.Connected)
            {
                await MarkConnectedAsync(run.Connection).ConfigureAwait(false);
                run = (await _upgrades!.GetLatestAsync(run.Connection, ct).ConfigureAwait(false))!;
            }

            var excused = runtime.HostRestartExpected;
            if (excused)
            {
                // The host restarts for another connection: the new version's window starts again after it.
                // What was seen just before the restart was announced says nothing about the version either.
                (healthySince, window) = (null, now + _options.UpgradeHealthWindow);
                (healthy, wasHealthy) = (false, false);
            }

            var failure = active.Cancelled.Task.IsCompleted || run.CancelRequested ? "cancelled"
                : runtime.TrialFaulted ? "faulted"
                : !healthy && (healthySince is not null || wasHealthy) ? "connectionLost"
                : !healthy && now >= window ? "notConnected"
                : null;
            if (failure is not null)
            {
                var current = await _upgrades!.GetLatestAsync(run.Connection, ct).ConfigureAwait(false);
                await _upgrades.TryUpdateAsync(current! with { Phase = UpgradePhase.RollingBack, Reason = Reason(failure) }, ct).ConfigureAwait(false);
                return;
            }

            if (healthy)
            {
                healthySince ??= now;
                if (now - healthySince >= _options.UpgradeStability)
                {
                    break;
                }
            }

            var until = healthySince is { } since ? since + _options.UpgradeStability : window;
            using var wake = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var timer = Task.Delay(until > now ? until - now : TimeSpan.Zero, _time, wake.Token);
            active.Awaited = [moved, active.Cancelled.Task, timer];
            await Task.WhenAny(active.Awaited).ConfigureAwait(false);
            await wake.CancelAsync().ConfigureAwait(false);
        }

        var latest = await _upgrades!.GetLatestAsync(run.Connection, ct).ConfigureAwait(false);
        var replaced = latest!.OldSecrets.Where(s => !runtime.Connection.Secrets.Values.Contains(s.Value)).ToDictionary(StringComparer.Ordinal);
        if (latest.CancelRequested || await _upgrades.TryUpdateAsync(Ended(latest, UpgradePhase.Upgraded, null, replaced), ct).ConfigureAwait(false) is not { } kept)
        {
            return;
        }

        var keptVersion = run.To.ToString();
        IntegrationLog.Upgraded(_logger, run.Connection.Value, keptVersion);
        await DeletePendingSecretsAsync(ct).ConfigureAwait(false);
        await AuditAsync("integrations.connectionUpgraded", AuditOutcome.Success, kept, run.StartedBy, "upgrade").ConfigureAwait(false);
        await runtime.EndTrialAsync().ConfigureAwait(false);
        await FinishedAsync(runtime).ConfigureAwait(false);
    }

    /// <summary>Stops the new version, puts the row and, when it is safe, the store back, and starts the old one.</summary>
    private async Task RollBackAsync(UpgradeRun run, ConnectionRuntime runtime, CancellationToken ct)
    {
        var clean = await runtime.SuspendAsync(drain: true).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var current = runtime.Connection;
        var reason = run.Reason ?? Reason("cancelled");
        var ended = Ended(run, UpgradePhase.RolledBack, reason, run.NewSecrets);
        ended = ended with { InstanceAbandoned = !clean && current.PackageVersion == run.To };
        var replaced = current.PackageVersion == run.To;
        if (replaced)
        {
            // A version that connected may have moved its cursors over events already recorded: going back would record them twice.
            // Kept whenever it is not certain the version never connected: it did, or the trial was started again meanwhile.
            if (!run.Connected && run.Starts <= 1)
            {
                var now = await _storeRepository.LoadAsync(run.Connection, ct).ConfigureAwait(false);
                foreach (var key in now.Keys.Where(k => !run.Store.ContainsKey(k)))
                {
                    await _storeRepository.DeleteAsync(run.Connection, key, ct).ConfigureAwait(false);
                }

                foreach (var (key, value) in run.Store)
                {
                    await _storeRepository.SetAsync(run.Connection, key, value, ct).ConfigureAwait(false);
                }
            }

            var old = current with { PackageVersion = run.From, Settings = run.OldSettings!.Value, Secrets = run.OldSecrets };
            if (await _upgrades!.TrySwitchAsync(old, current.Version, ended, ct).ConfigureAwait(false) is not { } done)
            {
                await SyncAsync(run.Connection, ct).ConfigureAwait(false);
                return;
            }

            current = done.Connection;
            ended = done.Run;
        }
        else if (await _upgrades!.TryUpdateAsync(ended, ct).ConfigureAwait(false) is { } saved)
        {
            ended = saved;
        }
        else
        {
            return;
        }

        var leftVersion = run.To.ToString();
        IntegrationLog.UpgradeRolledBack(_logger, run.Connection.Value, leftVersion, reason.Key);
        await DeletePendingSecretsAsync(ct).ConfigureAwait(false);
        await AuditAsync("integrations.connectionUpgradeRolledBack", AuditOutcome.Failure, ended, run.StartedBy, "upgrade").ConfigureAwait(false);
        await runtime.ResumeAsync(current, canary: false).ConfigureAwait(false);
        await FinishedAsync(runtime).ConfigureAwait(false);
    }

    private Task<UpgradeRun?> MarkConnectedAsync(ConnectionId id) => AmendAsync(id, run => run.FinishedAt is null && !run.Connected ? run with { Connected = true } : null);

    /// <summary>After a rollback, a connector that cannot read a newer cursor starts from now: the gap is made visible.</summary>
    private async Task NoteCursorGapAsync(ConnectionId id)
    {
        var noted = await AmendAsync(id, run => run is { Phase: UpgradePhase.RollingBack or UpgradePhase.RolledBack, EventsMissingSince: null }
            ? run with { EventsMissingSince = run.StartedAt }
            : null).ConfigureAwait(false);
        if (noted is not null)
        {
            var since = noted.StartedAt.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            IntegrationLog.CursorGap(_logger, id.Value, since);
        }
    }

    /// <summary>Changes the newest upgrade of a connection, reading it again while others write it; <paramref name="change"/> answers <see langword="null"/> when there is nothing to do.</summary>
    private async Task<UpgradeRun?> AmendAsync(ConnectionId id, Func<UpgradeRun, UpgradeRun?> change)
    {
        while (_upgrades is not null && await _upgrades.GetLatestAsync(id, CancellationToken.None).ConfigureAwait(false) is { } run && change(run) is { } next)
        {
            if (await _upgrades.TryUpdateAsync(next, CancellationToken.None).ConfigureAwait(false) is { } saved)
            {
                return saved;
            }
        }

        return null;
    }

    private async Task FinishedAsync(ConnectionRuntime runtime)
    {
        _active.TryRemove(runtime.Connection.Id, out _);
        await runtime.SetUpgradingAsync(false).ConfigureAwait(false);
    }

    private static KernelMessage Reason(string reason) => KernelMessage.Of("irt.upgrade." + reason);

    /// <summary>
    /// The record of a finished upgrade keeps nothing of the settings; the ids of the secrets to delete stay until they are
    /// deleted, so that a stop in between leaves none that nobody knows.
    /// </summary>
    private UpgradeRun Ended(UpgradeRun run, UpgradePhase phase, KernelMessage? reason, IReadOnlyDictionary<string, SecretId> toDelete) => run with
    {
        Phase = phase,
        Reason = reason,
        FinishedAt = _time.GetUtcNow(),
        OldSettings = null,
        OldSecrets = new Dictionary<string, SecretId>(),
        NewSecrets = toDelete,
        SecretsPending = toDelete.Count > 0,
        Store = new Dictionary<string, byte[]>(),
    };

    /// <summary>Deletes what finished upgrades left in the vault (after the end, and at the next start when that was cut short).</summary>
    private async Task DeletePendingSecretsAsync(CancellationToken ct)
    {
        if (_upgrades is null)
        {
            return;
        }

        foreach (var run in await _upgrades.ListSecretsPendingAsync(ct).ConfigureAwait(false))
        {
            // The stored row decides what is in use: the runtime may not have taken it yet.
            var used = (await _repository.GetAsync(run.Connection, ct).ConfigureAwait(false))?.Secrets.Values.ToHashSet() ?? [];
            if (await DeleteSecretsAsync(run.Connection, run.NewSecrets.Values.Where(s => !used.Contains(s))).ConfigureAwait(false))
            {
                await _upgrades.TryUpdateAsync(run with { NewSecrets = new Dictionary<string, SecretId>(), SecretsPending = false }, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task AuditAsync(string action, AuditOutcome outcome, UpgradeRun run, UserId? actor, string origin)
    {
        if (_audit is null)
        {
            return;
        }

        var details = JsonSerializer.SerializeToElement(new { from = run.From.ToString(), to = run.To.ToString(), reason = run.Reason?.Key });
        await _audit.WriteAsync(new AuditRecord(new AuditAction(action), outcome,
            actor is { } user ? AuditActor.User(user.Value, user.Value.ToString("D")) : AuditActor.System(origin),
            [new AuditObjectRef("connection", run.Connection.Value, Runtime(run.Connection)?.Connection.Name.Default)], null, details), CancellationToken.None).ConfigureAwait(false);
    }
}
