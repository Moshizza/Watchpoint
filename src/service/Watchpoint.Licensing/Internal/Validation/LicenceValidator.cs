using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Footprints;
using Watchpoint.Licensing.Internal.Requests;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Licensing.Internal.UsageCalculation;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>A persisted issue (<see cref="LicenceStatus.Issues"/>), kept only to recover <see cref="LicenceIssue.Since"/> across runs.</summary>
/// <param name="Kind">The issue kind.</param>
/// <param name="Since">When it first appeared.</param>
internal sealed record PersistedIssue(LicenceIssueKind Kind, DateTimeOffset Since) : IComparable<PersistedIssue>
{
    public int CompareTo(PersistedIssue? other) =>
        other is null ? 1 : (Kind, Since).CompareTo((other.Kind, other.Since));
}

/// <summary>
/// Runs the validation steps of spec LIC §7: loads the current licence, checks its signature (already verified by
/// <see cref="LicenceDocument.Parse(string)"/> at import), footprint, dates and quotas vs usage, and the clock guard; then
/// computes and caches the resulting <see cref="LicenceStatus"/>.
/// </summary>
internal sealed class LicenceValidator : IDisposable
{
    private const string TrialEdition = "professional";

    private static readonly Dictionary<LicenceIssueKind, TimeSpan> _grace = new()
    {
        [LicenceIssueKind.TemporaryOveruse] = TimeSpan.FromDays(30),
        [LicenceIssueKind.TermExpired] = TimeSpan.FromDays(30),
        [LicenceIssueKind.OnlineValidationOverdue] = TimeSpan.FromDays(7),
        [LicenceIssueKind.FootprintMismatch] = TimeSpan.FromDays(14),
        [LicenceIssueKind.NodeNotLicensed] = TimeSpan.FromDays(14),
        [LicenceIssueKind.Tampered] = TimeSpan.FromDays(3),
        [LicenceIssueKind.Unverifiable] = TimeSpan.FromDays(14),
    };

    // What only a licence that can be read says, or no longer says.
    private static readonly LicenceIssueKind[] _saidByTheLicence =
    [
        LicenceIssueKind.TemporaryOveruse, LicenceIssueKind.TermExpired, LicenceIssueKind.OnlineValidationOverdue, LicenceIssueKind.FootprintMismatch,
        LicenceIssueKind.NodeNotLicensed, LicenceIssueKind.Unverifiable,
    ];

    private readonly IDbContextFactory<LicensingDbContext> _dbFactory;
    private readonly IFootprintCollector _footprintCollector;
    private readonly ClockGuard _clockGuard;
    private readonly UsageCalculator _usageCalculator;
    private readonly InstallationIdProvider _installationId;
    private readonly IReleaseDateProvider _releaseDate;
    private readonly TimeProvider _time;
    private readonly ILogger<LicenceValidator> _logger;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private LicenceStatus? _cached;
    private readonly TrustedKeys _keys;
    private readonly TrialService? _trial;
    private readonly string _node;
    private readonly LastKnownStatus? _store;
    private readonly NodeFootprints? _footprints;
    private readonly IClusterMembership? _cluster;

    /// <summary>Creates the validator.</summary>
    public LicenceValidator(
        IDbContextFactory<LicensingDbContext> dbFactory,
        IFootprintCollector footprintCollector,
        ClockGuard clockGuard,
        UsageCalculator usageCalculator,
        InstallationIdProvider installationId,
        IReleaseDateProvider releaseDate,
        TimeProvider time,
        ILogger<LicenceValidator> logger,
        LastKnownStatus? lastKnown = null,
        TrustedKeys? keys = null,
        TrialService? trial = null,
        LicensingOptions? options = null,
        NodeFootprints? footprints = null,
        IClusterMembership? cluster = null)
    {
        _footprints = footprints;
        _cluster = cluster;
        _dbFactory = dbFactory;
        _footprintCollector = footprintCollector;
        _clockGuard = clockGuard;
        _usageCalculator = usageCalculator;
        _installationId = installationId;
        _releaseDate = releaseDate;
        _time = time;
        _logger = logger;
        _keys = keys ?? TrustedKeys.Embedded;
        _trial = trial;
        _node = options?.NodeId ?? "local";
        _store = lastKnown;

        if (lastKnown?.Read() is { } stored)
        {
            LastKnown = new LicenceStatus(stored.State, [.. stored.Issues.Select(i => new LicenceIssue(i.Kind, i.Since, i.GraceUntil, new Dictionary<string, object?>()) { Ended = i.Ended })],
                stored.Licence, Usage.Empty(stored.EvaluatedAt), stored.EvaluatedAt);
            CachedQuotas = stored.Quotas;
            CachedFeatures = new HashSet<string>(stored.Features, StringComparer.Ordinal);
        }
    }

    /// <summary>Gets the status stored by an earlier run of this node, or <see langword="null"/> when there is none.</summary>
    public LicenceStatus? LastKnown { get; }

    /// <summary>Gets the most recently computed status, or <see langword="null"/> before the first <see cref="ValidateAsync"/>.</summary>
    public LicenceStatus? Cached
    {
        get
        {
            lock (_gate)
            {
                return _cached;
            }
        }
    }

    /// <summary>Gets whether the last evaluation failed: what was known may no longer be so.</summary>
    public bool LastRunFailed { get; private set; }

    /// <summary>Gets the row of the licence the cached status was computed from; another node may have imported a newer one.</summary>
    public Guid? EvaluatedLicence { get; private set; }

    /// <summary>
    /// Checks a verified document against this installation before it is accepted (spec LIC §9): the nodes' footprints or
    /// the installation id. Its dates are checked by <see cref="CheckTerm"/>.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <returns>The refusal, or <see langword="null"/> when the document may become the current licence.</returns>
    public Error? CheckImport(LicenceDocument document)
    {
        var payload = document.Payload;
        if (payload.Type == LicenceType.OnlineValidated)
        {
            var licensed = payload.Site.InstallationId;
            if (!string.Equals(licensed, _installationId.Current, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(licensed, _installationId.ReadLegacy(), StringComparison.OrdinalIgnoreCase))
            {
                return Error.Create(ErrorKind.Unprocessable, LicensingErrors.InstallationMismatch);
            }
        }
        else
        {
            if (!_footprintCollector.Collect().TryGetValue(out var current, out var failed))
            {
                return failed;
            }

            var best = payload.Nodes.Select(n => (n.NodeId, FootprintMatcher.Match(n.Footprint, current).MatchedCount))
                .OrderByDescending(m => m.MatchedCount).FirstOrDefault();
            if (best.MatchedCount < FootprintMatcher.RequiredMatches)
            {
                return Error.Create(ErrorKind.Unprocessable, LicensingErrors.FootprintMismatch, ("node", best.NodeId), ("matched", best.MatchedCount));
            }
        }

        return null;
    }

    /// <summary>A licence that has ended is not accepted.</summary>
    /// <param name="payload">The licence.</param>
    /// <param name="now">The time it is held against.</param>
    /// <returns>The refusal, or <see langword="null"/>.</returns>
    public static Error? CheckTerm(LicencePayload payload, DateTimeOffset now) =>
        EndOf(payload.Model) is { } end && now > end ? Error.Create(ErrorKind.Unprocessable, LicensingErrors.Expired) : null;

    private static DateTimeOffset? EndOf(LicenceModel model) => model.Kind switch
    {
        LicenceModelKind.Subscription => model.TermEnd,
        LicenceModelKind.Trial or LicenceModelKind.Demo or LicenceModelKind.Developer => model.ExpiresAt,
        _ => null,
    };

    /// <summary>Raised when the computed <see cref="LicenceStatus"/> differs from the previously cached one.</summary>
    public event Action<LicenceStatus>? StatusChanged;

    /// <summary>Gets the active licence's resolved quotas (edition defaults overridden by the payload), or <see langword="null"/> when none.</summary>
    public UsageQuotas? CachedQuotas { get; private set; }

    /// <summary>Gets the active licence's resolved feature/option keys (edition defaults plus the payload's).</summary>
    public IReadOnlySet<string> CachedFeatures { get; private set; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Runs every validation step and updates <see cref="Cached"/> (spec LIC §7). Serialized (<see cref="_runGate"/>):
    /// the host's start-up task (<c>RunNowAsync</c>) and the scheduler's own immediate run on start can both call this
    /// around the same time, and running them concurrently would race on the first-time clock guard/history rows.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The new status.</returns>
    public async Task<LicenceStatus> ValidateAsync(CancellationToken ct)
    {
        await _runGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var status = await ValidateCoreAsync(ct).ConfigureAwait(false);
            LastRunFailed = false;
            return status;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastRunFailed = true;
            throw;
        }
        finally
        {
            _runGate.Release();
        }
    }

    private async Task<LicenceStatus> ValidateCoreAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        // Everything about the licence happens in its own time, which never goes back (spec LIC §7).
        var clockResult = await _clockGuard.CheckAsync(ct).ConfigureAwait(false);
        var now = clockResult.MaxSeenUtc;
        var open = await Findings.OpenAsync(db, _node, ct).ConfigureAwait(false);
        var previous = open.ToDictionary(f => f.Key, f => f.Value.Since);
        var issues = new List<LicenceIssue>();

        var licenceRow = await db.Licences.FirstOrDefaultAsync(l => l.Current, ct).ConfigureAwait(false);
        LicenceDocument? document = null;
        if (licenceRow is not null)
        {
            var parsed = LicenceDocument.Parse(licenceRow.Document, _keys);
            if (parsed.IsSuccess)
            {
                document = parsed.Value;
            }
            else
            {
                // A key or a format this build does not know (after a downgrade, a retired key) is no proof of an edit.
                var harmless = parsed.Error.Code.Value is LicenceFormatErrors.UnknownKey or LicenceFormatErrors.NoReleaseKey
                    || parsed.Error.Args.GetValueOrDefault("reason") is "newer_format";
                Add(issues, previous, now, harmless ? LicenceIssueKind.Unverifiable : LicenceIssueKind.Tampered, ("reason", parsed.Error.Code.Value));
            }
        }

        EvaluatedLicence = licenceRow?.Id;
        LicenceSummary? summary = null;
        if (document is not null)
        {
            summary = ValidateDocument(document, issues, previous, now);
            await CheckNodeAsync(document, issues, previous, now, ct).ConfigureAwait(false);
            if (document.Payload.Type == LicenceType.OnlineValidated)
            {
                CheckInstallation(db, licenceRow!, document.Payload.Site.InstallationId, issues, previous, now);
                await CheckOnlineAsync(db, document.Payload, issues, previous, now, ct).ConfigureAwait(false);
            }

            var resolvedQuotas = Editions.ResolveQuotas(document.Payload.Edition, document.Payload.Quotas);
            CachedQuotas = new UsageQuotas(resolvedQuotas.DeviceUnits, resolvedQuotas.DesktopSeats, resolvedQuotas.WebSeats, resolvedQuotas.MobileUsers, resolvedQuotas.Nodes, resolvedQuotas.RemoteHosts);
            CachedFeatures = new HashSet<string>(Editions.ResolveFeatures(document.Payload.Edition, document.Payload.Features), StringComparer.Ordinal);
        }
        else if (licenceRow is null)
        {
            CachedQuotas = null;
            CachedFeatures = new HashSet<string>(StringComparer.Ordinal);
        }
        else
        {
            // Not being readable repairs nothing: what was found before goes on, with its own time.
            foreach (var kind in _saidByTheLicence.Where(k => open.ContainsKey(k) && issues.All(i => i.Kind != k)))
            {
                Add(issues, previous, now, kind);
            }
        }

        // A licence that is stored and cannot be read keeps the limits last known during its grace (none known: nothing
        // is limited until it ends).
        var inTrial = false;
        if (licenceRow is null)
        {
            var trial = _trial is null ? null : await _trial.EnsureAsync(
                _installationId.Current, await db.Licences.AnyAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            if (trial is { Tampered: true })
            {
                Add(issues, previous, now, LicenceIssueKind.Tampered, ("source", "trial"));
            }

            if (trial?.StartedAt is { } started && now < started + TrialService.Length)
            {
                inTrial = true;
                // The trial limits device units (and, at a new connection, integrations): no seat limit (spec LIC §9).
                CachedQuotas = new UsageQuotas(TrialService.DeviceUnits, DesktopSeats: null, WebSeats: null, MobileUsers: null, Nodes: null, RemoteHosts: null);
                CachedFeatures = new HashSet<string>(Editions.ResolveFeatures(TrialEdition, []), StringComparer.Ordinal);
                summary = new LicenceSummary("trial", 0, TrialEdition, LicenceModelKind.Trial, started + TrialService.Length, []);
                if (started + TrialService.Length - now <= TrialService.EndingNotice)
                {
                    Add(issues, previous, now, LicenceIssueKind.TrialEnding, ("validUntil", started + TrialService.Length));
                }
            }
            else
            {
                Add(issues, previous, now, LicenceIssueKind.Missing);
            }
        }

        var usage = await _usageCalculator.ComputeAsync(ct).ConfigureAwait(false);
        if (document is not null)
        {
            ValidateQuotas(document, usage, issues, previous, now);
        }

        if (clockResult.Tampered)
        {
            Add(issues, previous, now, LicenceIssueKind.Tampered, ("source", "clock_guard"));
        }

        if (clockResult.RolledBack)
        {
            // Told, and nothing more: the licence does not depend on the system clock.
            Add(issues, previous, now, LicenceIssueKind.ClockRollback, ("clockUtc", _time.GetUtcNow()), ("maxSeenUtc", now));
            LicensingLog.ClockRollback(_logger, _time.GetUtcNow(), now);
        }

        if (_clockGuard.Clock.Ahead is { } ahead)
        {
            Add(issues, previous, now, LicenceIssueKind.ClockAhead, ("clockUtc", _time.GetUtcNow()),
                ("expectedUtc", _time.GetUtcNow() - ahead.By), ("countsFromUtc", _time.GetUtcNow() + ahead.Left));
        }

        // Tampering that was written over is no longer seen, and still open.
        if (open.TryGetValue(LicenceIssueKind.Tampered, out var tampering) && issues.All(i => i.Kind != LicenceIssueKind.Tampered))
        {
            Add(issues, previous, now, LicenceIssueKind.Tampered, ("since", tampering.Since));
        }

        var pause = _clockGuard.Pause;
        var found = await Findings.ReconcileAsync(_dbFactory, _node, issues, now, pause, ct).ConfigureAwait(false);
        await _clockGuard.PauseCountedAsync(pause, ct).ConfigureAwait(false);
        for (var i = 0; i < issues.Count; i++)
        {
            if (found.TryGetValue(issues[i].Kind, out var stored))
            {
                issues[i] = issues[i] with { Since = stored.Since, GraceUntil = stored.GraceUntil, Ended = stored.Ended };
            }
        }

        var state = ComputeState(licenceRow, inTrial, issues);
        var status = new LicenceStatus(state, issues, summary, usage, now);
        await PersistAsync(db, status, ct).ConfigureAwait(false);
        _store?.Write(new StoredStatus(state, [.. issues.Select(i => new PersistedStatusIssue(i.Kind, i.Since, i.GraceUntil, i.Ended))],
            summary, CachedQuotas, [.. CachedFeatures], now));

        if (document is not null && summary is not null && issues.Count == 0)
        {
            LicensingLog.LicenceValid(_logger, summary.LicenceId, summary.Version, summary.Edition, usage.DeviceUnits, state);
        }

        foreach (var issue in issues)
        {
            LicensingLog.IssueGrace(_logger, issue.Kind, issue.GraceUntil);
        }

        LicenceStatus? old;
        lock (_gate)
        {
            old = _cached;
            _cached = status;
        }

        if (old is null || old.State != status.State || !SameIssueKinds(old.Issues, status.Issues))
        {
            StatusChanged?.Invoke(status);
        }

        return status;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _runGate.Dispose();
        GC.SuppressFinalize(this);
    }

    private LicenceSummary ValidateDocument(LicenceDocument document, List<LicenceIssue> issues, IReadOnlyDictionary<LicenceIssueKind, DateTimeOffset> previous, DateTimeOffset now)
    {
        var payload = document.Payload;
        var matches = new List<NodeFootprintMatch>();

        if (payload.Type == LicenceType.HardwareBound)
        {
            var footprintResult = _footprintCollector.Collect();
            if (!footprintResult.IsSuccess)
            {
                Add(issues, previous, now, LicenceIssueKind.FootprintMismatch, ("reason", footprintResult.Error.Code.Value));
            }
            else
            {
                var current = footprintResult.Value;
                var bestMatch = 0;
                foreach (var node in payload.Nodes)
                {
                    var match = FootprintMatcher.Match(node.Footprint, current);
                    matches.Add(new NodeFootprintMatch(node.NodeId, match.MatchedCount));
                    bestMatch = Math.Max(bestMatch, match.MatchedCount);
                }

                if (payload.Nodes.Count == 0 || matches.All(m => m.MatchedCount < FootprintMatcher.RequiredMatches))
                {
                    Add(issues, previous, now, LicenceIssueKind.FootprintMismatch, ("matched", bestMatch));
                }
            }
        }

        var validUntil = EndOf(payload.Model);

        if (validUntil is { } end && now > end)
        {
            Add(issues, previous, now, LicenceIssueKind.TermExpired, ("validUntil", end));
        }

        if (payload.Model is { Kind: LicenceModelKind.Perpetual, SupportUntil: { } supportUntil } && _releaseDate.GetReleaseDate() > supportUntil)
        {
            Add(issues, previous, now, LicenceIssueKind.SupportExpired, ("supportUntil", supportUntil.ToString("O", System.Globalization.CultureInfo.InvariantCulture)));
        }

        return new LicenceSummary(payload.LicenceId, payload.Version, payload.Edition, payload.Model.Kind, validUntil, matches);
    }

    // The row remembers that it was accepted under the id of an older version, so that the nodes without that file agree.
    /// <summary>How long after the last check-in its absence is announced; a week later the site is restricted.</summary>
    public static readonly TimeSpan CheckInNotice = TimeSpan.FromDays(23);

    private static readonly TimeSpan _foundLate = TimeSpan.FromDays(4);

    private static readonly TimeSpan _graceAfterPause = TimeSpan.FromDays(14);

    // An online-validated licence is good for 30 days from its last accepted check-in, or from when it was first imported.
    private static async Task CheckOnlineAsync(LicensingDbContext db, LicencePayload licence, List<LicenceIssue> issues,
        Dictionary<LicenceIssueKind, DateTimeOffset> previous, DateTimeOffset now, CancellationToken ct)
    {
        var rows = await db.Licences.Where(l => l.LicenceId == licence.LicenceId && l.Version == licence.Version)
            .Select(l => l.ImportedAt).ToListAsync(ct).ConfigureAwait(false);
        var checkIn = await db.CheckIns.FirstOrDefaultAsync(c => c.LicenceId == licence.LicenceId, ct).ConfigureAwait(false);
        // Importing the same version again is no check-in.
        var last = rows.Count > 0 ? rows.Min() : now;
        if (checkIn?.LastSuccessAt is { } success && success > last)
        {
            last = success;
        }

        if (now - last >= CheckInNotice)
        {
            // Found in its first days, the time runs from day 23. A site that was off for longer has two weeks from now.
            var open = previous.TryGetValue(LicenceIssueKind.OnlineValidationOverdue, out var begun);
            var late = !open && now - last > CheckInNotice + _foundLate;
            begun = open ? begun : late ? now : last + CheckInNotice;
            var details = new Dictionary<string, object?>(StringComparer.Ordinal) { ["lastCheckIn"] = checkIn?.LastSuccessAt, ["flag"] = checkIn?.Flag };
            issues.Add(new LicenceIssue(LicenceIssueKind.OnlineValidationOverdue, begun,
                begun + (late ? _graceAfterPause : _grace[LicenceIssueKind.OnlineValidationOverdue]), details));
        }
    }

    /// <summary>
    /// Whether the licence covers this node of a cluster (spec LIC §10). It does not when it names another member and not this one, or when there are more members
    /// than it allows: those it names come first, then the older ones. A site of which it names no node has another problem, <c>FootprintMismatch</c>.
    /// </summary>
    private async Task CheckNodeAsync(LicenceDocument document, List<LicenceIssue> issues, IReadOnlyDictionary<LicenceIssueKind, DateTimeOffset> previous, DateTimeOffset now,
        CancellationToken ct)
    {
        if (_cluster is null || _footprints is null || !Guid.TryParse(_node, out var self))
        {
            return;
        }

        List<Guid> members = [.. _cluster.Members.Where(m => m.State != NodeState.Left).Select(m => m.Id.Value).Append(self).Distinct()];
        if (members.Count < 2)
        {
            return;
        }

        var payload = document.Payload;
        var mismatch = issues.FirstOrDefault(i => i.Kind == LicenceIssueKind.FootprintMismatch);
        var named = new HashSet<Guid>();
        if (payload.Type == LicenceType.HardwareBound)
        {
            foreach (var (id, footprint) in await _footprints.ReadAsync([.. members.Where(m => m != self).Select(m => m.ToString())], ct).ConfigureAwait(false))
            {
                if (payload.Nodes.Any(n => FootprintMatcher.Match(n.Footprint, footprint).MatchedCount >= FootprintMatcher.RequiredMatches))
                {
                    named.Add(Guid.Parse(id));
                }
            }

            if (mismatch is not null && named.Count > 0)
            {
                issues.Remove(mismatch);
                Add(issues, previous, now, LicenceIssueKind.NodeNotLicensed, ("reason", "not_named"));
                return;
            }

            if (mismatch is null)
            {
                named.Add(self);
            }
        }

        // The id of a node is a UUID v7: the older node has the smaller one.
        var limit = Editions.ResolveQuotas(payload.Edition, payload.Quotas).Nodes;
        if (limit is { } most && members.OrderBy(m => !named.Contains(m)).ThenBy(m => m.ToString(), StringComparer.Ordinal).ToList().IndexOf(self) >= most)
        {
            Add(issues, previous, now, LicenceIssueKind.NodeNotLicensed, ("quota", "nodes"), ("used", members.Count), ("limit", most));
        }
    }

    private void CheckInstallation(LicensingDbContext db, LicenceRecord licence, string licensed, List<LicenceIssue> issues,
        IReadOnlyDictionary<LicenceIssueKind, DateTimeOffset> previous, DateTimeOffset now)
    {
        bool Is(string? id) => string.Equals(licensed, id, StringComparison.OrdinalIgnoreCase);

        if (Is(_installationId.Current) || Is(licence.AcceptedInstallationId))
        {
            return;
        }

        if (_installationId.ReadLegacy() is { } legacy && Is(legacy))
        {
            db.Attach(licence);
            licence.AcceptedInstallationId = legacy;
            return;
        }

        Add(issues, previous, now, LicenceIssueKind.FootprintMismatch, ("reason", "installation_mismatch"));
    }

    private static void ValidateQuotas(LicenceDocument document, Usage usage, List<LicenceIssue> issues, IReadOnlyDictionary<LicenceIssueKind, DateTimeOffset> previous, DateTimeOffset now)
    {
        var quotas = Editions.ResolveQuotas(document.Payload.Edition, document.Payload.Quotas);
        CheckQuota(quotas.DeviceUnits, usage.DeviceUnits, "deviceUnits", issues, previous, now);
        CheckQuota(quotas.DesktopSeats, usage.DesktopSeats, "desktopSeats", issues, previous, now);
        CheckQuota(quotas.WebSeats, usage.WebSeats, "webSeats", issues, previous, now);
        CheckQuota(quotas.MobileUsers, usage.MobileUsers, "mobileUsers", issues, previous, now);
        CheckQuota(quotas.RemoteHosts, usage.RemoteHosts, "remoteHosts", issues, previous, now);
    }

    private static void CheckQuota(decimal? limit, decimal used, string name, List<LicenceIssue> issues, IReadOnlyDictionary<LicenceIssueKind, DateTimeOffset> previous, DateTimeOffset now)
    {
        if (limit is { } max && used > max)
        {
            Add(issues, previous, now, LicenceIssueKind.TemporaryOveruse, ("quota", name), ("used", used), ("limit", max));
        }
    }

    private static void Add(List<LicenceIssue> issues, IReadOnlyDictionary<LicenceIssueKind, DateTimeOffset> previous, DateTimeOffset now, LicenceIssueKind kind, params (string Key, object? Value)[] details)
    {
        var since = previous.TryGetValue(kind, out var existing) ? existing : now;
        var graceUntil = _grace.TryGetValue(kind, out var span) ? since + span : (DateTimeOffset?)null;
        issues.Add(new LicenceIssue(kind, since, graceUntil, details.ToDictionary(d => d.Key, d => d.Value)));
    }

    private static LicenceState ComputeState(LicenceRecord? licenceRow, bool inTrial, IReadOnlyList<LicenceIssue> issues)
    {
        if (licenceRow is null && !inTrial && issues.All(i => i.Kind is LicenceIssueKind.Missing or LicenceIssueKind.ClockRollback or LicenceIssueKind.ClockAhead))
        {
            return LicenceState.Unlicensed;
        }

        if ((licenceRow is null && !inTrial) || issues.Any(i => i.Ended))
        {
            return LicenceState.Restricted;
        }

        if (issues.Any(i => i.GraceUntil is not null))
        {
            return LicenceState.Grace;
        }

        return inTrial ? LicenceState.Trial : LicenceState.Licensed;
    }

    // The history holds the changes, not every evaluation.
    private static async Task PersistAsync(LicensingDbContext db, LicenceStatus status, CancellationToken ct)
    {
        var persisted = status.Issues.Select(i => new PersistedIssue(i.Kind, i.Since)).ToList();
        var issues = JsonSerializer.Serialize(persisted, LicensingJsonContext.Default.ListPersistedIssue);
        var state = status.State.ToString();

        // Ordered by id (UUID v7, time-ordered), not At: SQLite cannot translate ORDER BY on DateTimeOffset.
        var last = await db.StatusHistory.OrderByDescending(h => h.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (last is null || last.State != state || !SameAs(last.Issues, persisted))
        {
            db.StatusHistory.Add(new StatusHistoryRecord { Id = Guid.CreateVersion7(), At = status.EvaluatedAt, State = state, Issues = issues });
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    // By value: the database may give the JSON back written differently.
    private static bool SameAs(string stored, List<PersistedIssue> issues)
    {
        try
        {
            return JsonSerializer.Deserialize(stored, LicensingJsonContext.Default.ListPersistedIssue) is { } last
                && last.Order().SequenceEqual(issues.Order());
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool SameIssueKinds(IReadOnlyList<LicenceIssue> a, IReadOnlyList<LicenceIssue> b) =>
        a.Select(i => i.Kind).OrderBy(k => k).SequenceEqual(b.Select(i => i.Kind).OrderBy(k => k));
}
