using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Identity.Contracts;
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

    // What only a licence that can be read says, or no longer says.
    private static readonly LicenceIssueKind[] _saidByTheLicence =
    [
        LicenceIssueKind.TemporaryOveruse, LicenceIssueKind.TermExpired, LicenceIssueKind.OnlineValidationOverdue, LicenceIssueKind.FootprintMismatch,
        LicenceIssueKind.NodeNotLicensed, LicenceIssueKind.Unverifiable,
    ];

    private readonly IDbContextFactory<LicensingDbContext> _dbFactory;
    private readonly IFootprintCollector _footprintCollector;
    private readonly LicenceRecords _records;
    private readonly UsageCalculator _usageCalculator;
    private readonly InstallationIdProvider _installationId;
    private readonly IReleaseDateProvider _releaseDate;
    private readonly TimeProvider _time;
    private readonly ILogger<LicenceValidator> _logger;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private LicenceStatus? _cached;
    private LicenceStatus? _evaluated;
    private readonly TrustedKeys _keys;
    private readonly bool _trial;
    private readonly string _node;
    private readonly NodeFootprints? _footprints;
    private readonly IClusterMembership? _cluster;
    private readonly SecondCount? _second;
    private readonly ChipKeys? _chip;
    private readonly FirstVersion? _first;
    private readonly ClientAddresses? _clients;
    private DateTimeOffset? _differ;
    private decimal? _counted;

    /// <summary>Creates the validator.</summary>
    public LicenceValidator(
        IDbContextFactory<LicensingDbContext> dbFactory,
        IFootprintCollector footprintCollector,
        LicenceRecords records,
        UsageCalculator usageCalculator,
        InstallationIdProvider installationId,
        IReleaseDateProvider releaseDate,
        TimeProvider time,
        ILogger<LicenceValidator> logger,
        TrustedKeys? keys = null,
        bool trial = true,
        LicensingOptions? options = null,
        NodeFootprints? footprints = null,
        IClusterMembership? cluster = null,
        SecondCount? second = null,
        ChipKeys? chip = null,
        FirstVersion? first = null,
        ClientAddresses? clients = null)
    {
        _first = first;
        _clients = clients;
        _chip = chip;
        _second = second;
        _footprints = footprints;
        _cluster = cluster;
        _dbFactory = dbFactory;
        _footprintCollector = footprintCollector;
        _records = records;
        _usageCalculator = usageCalculator;
        _installationId = installationId;
        _releaseDate = releaseDate;
        _time = time;
        _logger = logger;
        _keys = keys ?? TrustedKeys.Embedded;
        _trial = trial;
        _node = options?.NodeId ?? "local";

        if (records.ReadStatus() is { } stored)
        {
            LastKnown = new LicenceStatus(stored.State, [.. stored.Issues.Select(i => new LicenceIssue(i.Kind, i.Since, i.GraceUntil, new Dictionary<string, object?>()) { Ended = i.Ended })],
                stored.Licence, Usage.Empty(stored.EvaluatedAt), stored.EvaluatedAt);
            Limits = new LicenceLimits(stored.Quotas, new HashSet<string>(stored.Features, StringComparer.Ordinal));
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

    /// <summary>How long the licence cannot be evaluated before anybody is told: a database that restarts is no news.</summary>
    public static readonly TimeSpan UnknownNotice = TimeSpan.FromHours(1);

    /// <summary>How long two counts may differ: a change is in the database before every node has it in memory.</summary>
    public static readonly TimeSpan CountsSettle = TimeSpan.FromMinutes(30);

    /// <summary>The reason of a finding when a server has the licensed parts but not the licensed key in its chip.</summary>
    public const string ChipReason = "chip_key";

    /// <summary>The same when the chip did not answer, or may not be used.</summary>
    public const string ChipUnusableReason = "chip_unusable";

    /// <summary>The same when it is no match only because parts could not be read: nothing says that they are others.</summary>
    public const string PartsUnreadableReason = "parts_unreadable";

    /// <summary>Gets the row of the licence the cached status was computed from; another node may have imported a newer one.</summary>
    public Guid? EvaluatedLicence { get; private set; }

    /// <summary>
    /// Checks a verified document against this installation before it is accepted (spec LIC §9): the nodes' footprints or
    /// the installation id. Its dates are checked by <see cref="CheckTerm"/>.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <param name="ct">Cancels the check.</param>
    /// <returns>The refusal, or <see langword="null"/> when the document may become the current licence.</returns>
    public async Task<Error?> CheckImportAsync(LicenceDocument document, CancellationToken ct)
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

            var best = payload.Nodes.Select(n => (n.NodeId, FootprintMatcher.Match(n.Footprint, current.For(n.Footprint)).MatchedCount))
                .OrderByDescending(m => m.MatchedCount).FirstOrDefault();
            var chip = await ReadChipAsync(payload, ct).ConfigureAwait(false);
            if (!payload.Nodes.Any(n => n.Names(current.For(n.Footprint), chip.Key)))
            {
                if (WithoutItsKey(payload, current) is { } node)
                {
                    return Error.Create(ErrorKind.Unprocessable, LicensingErrors.ChipKeyMismatch, ("node", node.NodeId));
                }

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
    public UsageQuotas? CachedQuotas => Limits.Quotas;

    /// <summary>Gets the active licence's resolved feature/option keys (edition defaults plus the payload's).</summary>
    public IReadOnlySet<string> CachedFeatures => Limits.Features;

    /// <summary>Gets what the licence allows, with the signed licence it comes from.</summary>
    public LicenceLimits Limits { get; private set; } = LicenceLimits.None;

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
            return await ValidateCoreAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await GoOnAsync(ct).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _runGate.Release();
        }
    }

    /// <summary>
    /// Without an evaluation the state last known goes on (spec LIC §7): what was found runs out, and after two weeks of running without an
    /// evaluation the site is restricted until there is one. Each day with evaluations gives one of them back.
    /// </summary>
    private async Task GoOnAsync(CancellationToken ct)
    {
        try
        {
            var (record, now, unknown) = await _records.FailedAsync(ct).ConfigureAwait(false);
            var known = _evaluated ?? LastKnown;
            var open = record is null ? [] : Findings.Open(record, _node);
            var issues = (known?.Issues ?? []).Where(i => i.Kind is not (LicenceIssueKind.ClockRollback or LicenceIssueKind.ClockAhead)).Select(i =>
            {
                var until = open.GetValueOrDefault(i.Kind)?.GraceUntil ?? i.GraceUntil;
                return i with { GraceUntil = until, Ended = i.Ended || now > until };
            }).ToList();
            AddClock(issues, new Dictionary<LicenceIssueKind, DateTimeOffset>(), now);
            if (unknown.For - unknown.Before >= UnknownNotice)
            {
                var left = Findings.Grace[LicenceIssueKind.StateUnknown] - unknown.For;
                issues.Add(new LicenceIssue(LicenceIssueKind.StateUnknown, unknown.Since, now + left, new Dictionary<string, object?>()) { Ended = left <= TimeSpan.Zero });
            }

            var state = known?.State is LicenceState.Restricted or LicenceState.Unlicensed ? known.State
                : issues.Any(i => i.Ended) ? LicenceState.Restricted
                : issues.Any(i => i.GraceUntil is not null) ? LicenceState.Grace
                : known?.State ?? LicenceState.Unknown;
            Publish(new LicenceStatus(state, issues, known?.Licence, known?.Usage ?? Usage.Empty(now), now));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LicensingLog.ValidationFailed(_logger, ex);
        }
    }

    private void Publish(LicenceStatus status)
    {
        LicenceStatus? old;
        lock (_gate)
        {
            old = _cached;
            _cached = status;
        }

        if (old is null || old.State != status.State || !SameIssueKinds(old.Issues, status.Issues) || TermNotice.Said(old) != TermNotice.Said(status))
        {
            StatusChanged?.Invoke(status);
        }
    }

    /// <summary>
    /// The registry of this node and the database must come to the same use; for a moment they may not (spec LIC §6). When it lasts it is told, and the
    /// larger one is held against the limit.
    /// </summary>
    /// <returns>The use that is held against the limit.</returns>
    private async Task<decimal> CountAgainAsync(decimal first, List<LicenceIssue> issues, Dictionary<LicenceIssueKind, DateTimeOffset> previous, DateTimeOffset now, CancellationToken ct)
    {
        if (_second is null)
        {
            return first;
        }

        decimal second;
        try
        {
            _counted = second = await _second.DeviceUnitsAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Nothing is known of it now: what was found stays.
            LicensingLog.UsageRecomputeFailed(_logger, ex);
            if (!previous.ContainsKey(LicenceIssueKind.CountsDiffer))
            {
                return first;
            }

            if (_counted is not { } last || last == first)
            {
                Add(issues, previous, now, LicenceIssueKind.CountsDiffer);
                return first;
            }

            second = last;
        }

        if (first == second)
        {
            _differ = null;
            return first;
        }

        _differ ??= now;
        LicensingLog.CountsDiffer(_logger, first, second);
        if (!previous.ContainsKey(LicenceIssueKind.CountsDiffer) && now - _differ < CountsSettle)
        {
            return first;
        }

        Add(issues, previous, now, LicenceIssueKind.CountsDiffer, ("first", first), ("second", second));
        return Math.Max(first, second);
    }

    private void AddClock(List<LicenceIssue> issues, Dictionary<LicenceIssueKind, DateTimeOffset> previous, DateTimeOffset now)
    {
        if (_records.Clock.Behind is not null)
        {
            // Told, and nothing more: the licence does not depend on the system clock.
            Add(issues, previous, now, LicenceIssueKind.ClockRollback, ("clockUtc", _time.GetUtcNow()), ("maxSeenUtc", now));
            LicensingLog.ClockRollback(_logger, _time.GetUtcNow(), now);
        }

        if (_records.Clock.Ahead is { } ahead)
        {
            Add(issues, previous, now, LicenceIssueKind.ClockAhead, ("clockUtc", _time.GetUtcNow()),
                ("expectedUtc", _time.GetUtcNow() - ahead.By), ("countsFromUtc", _time.GetUtcNow() + ahead.Left));
        }
    }

    private async Task<LicenceStatus> ValidateCoreAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        // Everything about the licence happens in its own time, which never goes back (spec LIC §7).
        var record = await _records.CheckAsync(ct).ConfigureAwait(false);

        var licenceRow = await db.Licences.FirstOrDefaultAsync(l => l.Current, ct).ConfigureAwait(false);
        LicenceDocument? document = null;
        Error? refused = null;
        if (licenceRow is not null)
        {
            var parsed = LicenceDocument.Parse(licenceRow.Document, _keys);
            if (parsed.IsSuccess)
            {
                document = parsed.Value;
                if (!record.Knows(document.Payload) || (record.WasInterrupted(document.Payload, licenceRow.Id)
                    && await db.Licences.AnyAsync(l => l.Id == record.CurrentRow, ct).ConfigureAwait(false)))
                {
                    // A node of an older version imported it, or this one stopped right after it did.
                    await _records.AcceptAsync(document.Payload, licenceRow.Id, ct).ConfigureAwait(false);
                    record = await _records.CheckAsync(ct).ConfigureAwait(false);
                }
            }
            else
            {
                refused = parsed.Error;
            }
        }

        var now = record.Time;
        var open = Findings.Open(record, _node);
        var previous = open.ToDictionary(f => f.Key, f => f.Value.Since);
        var issues = new List<LicenceIssue>();
        if (refused is not null)
        {
            // A key or a format this build does not know (after a downgrade, a retired key) is no proof of an edit.
            var harmless = refused.Code.Value is LicenceFormatErrors.UnknownKey or LicenceFormatErrors.NoReleaseKey
                || refused.Args.GetValueOrDefault("reason") is "newer_format";
            Add(issues, previous, now, harmless ? LicenceIssueKind.Unverifiable : LicenceIssueKind.Tampered, ("reason", refused.Code.Value));
        }

        // A database that was put back to an earlier day: the site had another licence, or any at all.
        var outdated = record.Current is { } last && refused is null && (licenceRow is null || licenceRow.LicenceId != last.Id || licenceRow.Version != last.Version);
        if (outdated)
        {
            Add(issues, previous, now, LicenceIssueKind.LicenceOutdated, ("licenceId", record.Current!.Id), ("version", record.Current.Version));
        }

        EvaluatedLicence = licenceRow?.Id;
        LicenceSummary? summary = null;
        if (document is not null)
        {
            summary = ValidateDocument(document, await ReadChipAsync(document.Payload, ct).ConfigureAwait(false), issues, previous, now);
            await CheckNodeAsync(document, issues, previous, now, ct).ConfigureAwait(false);
            var online = document.Payload.Type == LicenceType.OnlineValidated;
            if (!IsForThisInstallation(db, licenceRow!, document.Payload.Site.InstallationId)
                && issues.All(i => i.Kind is not (LicenceIssueKind.FootprintMismatch or LicenceIssueKind.NodeNotLicensed)))
            {
                // On the licensed hardware it is told, and nothing more: an installation made anew has another id.
                Add(issues, previous, now, online ? LicenceIssueKind.FootprintMismatch : LicenceIssueKind.OtherInstallation, ("reason", "installation_mismatch"));
            }

            if (online)
            {
                await CheckOnlineAsync(db, document.Payload, record.Validated ?? now, issues, previous, now, ct).ConfigureAwait(false);
            }

            Limits = LicenceLimits.Of(document.Payload, licenceRow!.Document);
        }
        else if (licenceRow is null && !outdated)
        {
            Limits = LicenceLimits.None;
        }
        else
        {
            // Not being readable, or not being there any more, repairs nothing: what was found before goes on, with its own time.
            foreach (var kind in _saidByTheLicence.Where(k => open.ContainsKey(k) && issues.All(i => i.Kind != k)))
            {
                Add(issues, previous, now, kind);
            }
        }

        // A licence that is stored and cannot be read, or that the database has lost, keeps the limits last known during its grace (none known: nothing
        // is limited until it ends).
        var inTrial = false;
        if (licenceRow is null)
        {
            var licensed = !_trial || record.Licences.Count > 0 || await db.Licences.AnyAsync(ct).ConfigureAwait(false);
            if (record.TrialStart is null && !licensed)
            {
                var published = _first is null ? null : await _first.PublishedAtAsync(ct).ConfigureAwait(false);
                record = await _records.UpdateAsync(r => r with { TrialStart = r.TrialStart ?? (published < r.Time ? published : r.Time) }, ct).ConfigureAwait(false);
            }

            if (_trial && !outdated && record.TrialEnd is { } end && now < end)
            {
                inTrial = true;
                // The trial limits device units (and, at a new connection, integrations): no seat limit (spec LIC §9).
                Limits = new LicenceLimits(new UsageQuotas(TrialService.DeviceUnits, DesktopSeats: null, WebSeats: null, MobileUsers: null, Nodes: null, RemoteHosts: null),
                    new HashSet<string>(Editions.ResolveFeatures(TrialEdition, []), StringComparer.Ordinal));
                summary = new LicenceSummary("trial", 0, TrialEdition, LicenceModelKind.Trial, end, []);
                if (end - now <= TermNotice.LastWeek)
                {
                    Add(issues, previous, now, LicenceIssueKind.TrialEnding, ("validUntil", end));
                }
            }
            else if (!outdated)
            {
                Add(issues, previous, now, LicenceIssueKind.Missing);
            }
        }

        var usage = await _usageCalculator.ComputeAsync(ct).ConfigureAwait(false);
        var units = await CountAgainAsync(usage.DeviceUnits, issues, previous, now, ct).ConfigureAwait(false);
        if (document is not null)
        {
            ValidateQuotas(document, usage with { DeviceUnits = units }, issues, previous, now);
            ValidateFeatures(document.Payload, usage, issues, previous, now);
        }

        var copied = _records.OtherMachine ? "node" : document?.Payload is { Type: LicenceType.OnlineValidated } checkedIn
            && await db.CheckIns.AnyAsync(c => c.Flag == "duplicate" && c.LicenceId == checkedIn.LicenceId, ct).ConfigureAwait(false) ? "portal" : null;
        if (copied is not null)
        {
            // Told, and nothing more: nobody can say here which of the two is the right one.
            Add(issues, previous, now, LicenceIssueKind.LicenceCopied, ("seenBy", copied));
        }

        if (_clients?.Look() == true)
        {
            Add(issues, previous, now, LicenceIssueKind.ClientAtTwoAddresses);
        }

        AddClock(issues, previous, now);

        // What was written over is no longer seen, and still open.
        foreach (var (kind, finding) in open.Where(f => SiteRecord.OnlyByLicence(f.Value.Kind) && issues.All(i => i.Kind != f.Key)))
        {
            Add(issues, previous, now, kind, ("since", finding.Since));
        }

        record = await _records.UpdateAsync(
            r => Findings.Reconcile(licenceRow is not null && r.Current == new LicenceVersion(licenceRow.LicenceId, licenceRow.Version) ? r with { CurrentRow = licenceRow.Id } : r, _node, issues),
            ct).ConfigureAwait(false);
        var found = Findings.Open(record, _node);
        for (var i = 0; i < issues.Count; i++)
        {
            if (found.TryGetValue(issues[i].Kind, out var stored))
            {
                issues[i] = issues[i] with { Since = stored.Since, GraceUntil = stored.GraceUntil, Ended = stored.EndedAt is not null };
            }
        }

        var state = ComputeState(licenceRow, inTrial, issues);
        var status = new LicenceStatus(state, issues, summary, usage, now);
        await PersistAsync(db, status, ct).ConfigureAwait(false);
        await _records.KeepStatusAsync(record, new StoredStatus(state, [.. issues.Select(i => new PersistedStatusIssue(i.Kind, i.Since, i.GraceUntil, i.Ended))],
            summary, CachedQuotas, [.. CachedFeatures], now), ct).ConfigureAwait(false);

        if (document is not null && summary is not null && issues.Count == 0)
        {
            LicensingLog.LicenceValid(_logger, summary.LicenceId, summary.Version, summary.Edition, usage.DeviceUnits, state);
        }

        foreach (var issue in issues)
        {
            LicensingLog.IssueGrace(_logger, issue.Kind, issue.GraceUntil);
        }

        _evaluated = status;
        Publish(status);
        return status;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _runGate.Dispose();
        GC.SuppressFinalize(this);
    }

    // The parts are those of a licensed server, and only its key is missing: the chip was cleared or switched off, or the mainboard changed.
    private static NodeFootprint? WithoutItsKey(LicencePayload payload, FootprintReading current) =>
        payload.Nodes.FirstOrDefault(n => n.ChipKey is not null && FootprintMatcher.Match(n.Footprint, current.For(n.Footprint)).IsMatch);

    // Only for a licence that names a key.
    private async Task<ChipReading> ReadChipAsync(LicencePayload payload, CancellationToken ct) =>
        _chip is not null && payload.Type == LicenceType.HardwareBound && payload.Nodes.Any(n => n.ChipKey is not null)
            ? await _chip.ReadAsync(ct).ConfigureAwait(false)
            : ChipReading.Missing;

    private LicenceSummary ValidateDocument(LicenceDocument document, ChipReading chip, List<LicenceIssue> issues, IReadOnlyDictionary<LicenceIssueKind, DateTimeOffset> previous, DateTimeOffset now)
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
                    var match = FootprintMatcher.Match(node.Footprint, current.For(node.Footprint));
                    matches.Add(new NodeFootprintMatch(node.NodeId, match.MatchedCount, node.ChipKey is null ? null : node.ChipKey == chip.Key));
                    bestMatch = Math.Max(bestMatch, match.MatchedCount);
                }

                if (!payload.Nodes.Any(n => n.Names(current.For(n.Footprint), chip.Key)))
                {
                    if (WithoutItsKey(payload, current) is not null)
                    {
                        Add(issues, previous, now, LicenceIssueKind.FootprintMismatch, ("matched", bestMatch), ("reason", chip.State == ChipState.Unusable ? ChipUnusableReason : ChipReason));
                    }
                    else if (payload.Nodes.Any(n => n.ChipKey is null && current.IsUnreadable(n.Footprint)))
                    {
                        Add(issues, previous, now, LicenceIssueKind.FootprintMismatch, ("matched", bestMatch), ("reason", PartsUnreadableReason));
                    }
                    else
                    {
                        Add(issues, previous, now, LicenceIssueKind.FootprintMismatch, ("matched", bestMatch));
                    }
                }
            }
        }

        var validUntil = EndOf(payload.Model);

        if (validUntil is { } end && now > end)
        {
            Add(issues, previous, now, LicenceIssueKind.TermExpired, ("validUntil", end));
        }
        else if (validUntil is { } ending && TermNotice.Of(payload.Model.Kind, ending, now) is { } soon)
        {
            Add(issues, previous, now, soon, ("validUntil", ending));
        }

        if (payload.Model is { Kind: LicenceModelKind.Perpetual, SupportUntil: { } supportUntil } && _releaseDate.GetReleaseDate() > supportUntil)
        {
            Add(issues, previous, now, LicenceIssueKind.SupportExpired, ("supportUntil", supportUntil.ToString("O", System.Globalization.CultureInfo.InvariantCulture)));
        }

        return new LicenceSummary(payload.LicenceId, payload.Version, payload.Edition, payload.Model.Kind, validUntil, matches) { Online = payload.Type == LicenceType.OnlineValidated };
    }

    // The row remembers that it was accepted under the id of an older version, so that the nodes without that file agree.
    /// <summary>How long after the last check-in its absence is announced; a week later the site is restricted.</summary>
    public static readonly TimeSpan CheckInNotice = TimeSpan.FromDays(23);

    private static readonly TimeSpan _foundLate = TimeSpan.FromDays(4);

    private static readonly TimeSpan _graceAfterPause = TimeSpan.FromDays(14);

    // An online-validated licence is good for 30 days from its last accepted check-in, or from when it was first imported.
    private static async Task CheckOnlineAsync(LicensingDbContext db, LicencePayload licence, DateTimeOffset last, List<LicenceIssue> issues,
        Dictionary<LicenceIssueKind, DateTimeOffset> previous, DateTimeOffset now, CancellationToken ct)
    {
        if (now - last >= CheckInNotice)
        {
            // Found in its first days, the time runs from day 23. A site that was off for longer has two weeks from now.
            var open = previous.TryGetValue(LicenceIssueKind.OnlineValidationOverdue, out var begun);
            var late = !open && now - last > CheckInNotice + _foundLate;
            begun = open ? begun : late ? now : last + CheckInNotice;
            var checkIn = await db.CheckIns.FirstOrDefaultAsync(c => c.LicenceId == licence.LicenceId, ct).ConfigureAwait(false);
            var details = new Dictionary<string, object?>(StringComparer.Ordinal) { ["lastCheckIn"] = checkIn?.LastSuccessAt, ["flag"] = checkIn?.Flag };
            issues.Add(new LicenceIssue(LicenceIssueKind.OnlineValidationOverdue, begun,
                begun + (late ? _graceAfterPause : Findings.Grace[LicenceIssueKind.OnlineValidationOverdue]), details));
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
            foreach (var (id, node) in await _footprints.ReadAsync([.. members.Where(m => m != self).Select(m => m.ToString())], ct).ConfigureAwait(false))
            {
                if (payload.Nodes.Any(n => n.Names(node.Footprint, node.ChipKey)))
                {
                    named.Add(Guid.Parse(id));
                }
            }

            if (mismatch is not null && named.Count > 0)
            {
                issues.Remove(mismatch);
                var chip = mismatch.Details.GetValueOrDefault("reason") as string;
                Add(issues, previous, now, LicenceIssueKind.NodeNotLicensed, ("reason", chip is ChipReason or ChipUnusableReason ? chip : "not_named"));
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

    private bool IsForThisInstallation(LicensingDbContext db, LicenceRecord licence, string licensed)
    {
        bool Is(string? id) => string.Equals(licensed, id, StringComparison.OrdinalIgnoreCase);

        if (Is(_installationId.Current) || Is(licence.AcceptedInstallationId))
        {
            return true;
        }

        if (_installationId.ReadLegacy() is { } legacy && Is(legacy))
        {
            db.Attach(licence);
            licence.AcceptedInstallationId = legacy;
            return true;
        }

        return false;
    }

    // What is refused where somebody signs in, or where a remote host is paired, restricts nothing afterwards: above their limit these are shown. Nothing refuses what a
    // failover or an import brings in device units: these have their time.
    private void ValidateQuotas(LicenceDocument document, Usage usage, List<LicenceIssue> issues, IReadOnlyDictionary<LicenceIssueKind, DateTimeOffset> previous, DateTimeOffset now)
    {
        var quotas = Editions.ResolveQuotas(document.Payload.Edition, document.Payload.Quotas);
        CheckQuota(quotas.DeviceUnits, usage.DeviceUnits, "deviceUnits", issues, previous, now);
        (string Name, int? Used, int? Limit)[] shown =
        [
            ("desktopSeats", _usageCalculator.SeatsHeldAgainst(ClientKind.Desktop, quotas.DesktopSeats), quotas.DesktopSeats),
            ("webSeats", _usageCalculator.SeatsHeldAgainst(ClientKind.Web, quotas.WebSeats), quotas.WebSeats),
            ("mobileUsers", usage.MobileUsers, quotas.MobileUsers),
            ("remoteHosts", usage.RemoteHosts, quotas.RemoteHosts),
        ];
        if (shown.FirstOrDefault(q => q.Used > q.Limit) is { Name: not null } over)
        {
            Add(issues, previous, now, LicenceIssueKind.QuotaExceeded, ("quota", over.Name), ("used", over.Used), ("limit", over.Limit));
        }
    }

    // A line only for what is refused as well when it is new (spec LIC §10). A trial includes any two integrations, whatever its list says.
    private void ValidateFeatures(LicencePayload payload, Usage usage, List<LicenceIssue> issues, IReadOnlyDictionary<LicenceIssueKind, DateTimeOffset> previous, DateTimeOffset now)
    {
        if (payload.Model.Kind == LicenceModelKind.Trial)
        {
            return;
        }

        var missing = usage.Features.Where(f => f.StartsWith("int.", StringComparison.Ordinal) || f == FeatureUsage.Scripting)
            .Except(Editions.ResolveFeatures(payload.Edition, payload.Features), StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (missing.Count > 0)
        {
            Add(issues, previous, now, LicenceIssueKind.FeatureMissing,
                [("features", missing), .. missing.Contains(FeatureUsage.Scripting) ? [("scripts", _usageCalculator.ScriptsRun switch { true => "running", false => "stopped", null => "unknown" })] : Array.Empty<(string, object?)>()]);
        }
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
        var graceUntil = Findings.Grace.TryGetValue(kind, out var span) ? since + span : (DateTimeOffset?)null;
        issues.Add(new LicenceIssue(kind, since, graceUntil, details.ToDictionary(d => d.Key, d => d.Value)));
    }

    private static LicenceState ComputeState(LicenceRecord? licenceRow, bool inTrial, IReadOnlyList<LicenceIssue> issues)
    {
        if (licenceRow is null && !inTrial && issues.All(i => i.Kind is LicenceIssueKind.Missing or LicenceIssueKind.ClockRollback or LicenceIssueKind.ClockAhead
            or LicenceIssueKind.CountsDiffer or LicenceIssueKind.LicenceCopied or LicenceIssueKind.ClientAtTwoAddresses))
        {
            return LicenceState.Unlicensed;
        }

        if ((licenceRow is null && !inTrial && issues.All(i => i.Kind != LicenceIssueKind.LicenceOutdated)) || issues.Any(i => i.Ended))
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
