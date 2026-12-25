using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Drafts;
using Watchpoint.Configuration.Internal.Versions;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Configuration.Internal.Publish;

/// <summary>
/// Publishes change sets (spec CFG §7.1): the draft is locked (<c>Publishing</c>), the publish lock taken, the draft
/// validated again against the live configuration, base versions checked, then every module applies its entries in one
/// transaction of the configuration database (catalogue order), with the version row, its inverse and its diff. After
/// the commit the modules update their memory, <c>config.published</c> is appended and the publish audited. A failure
/// before the commit rolls everything back; nothing is applied. In a cluster the node is first brought up to date, and a
/// publish starts again when another writer touched the same parts between its check and its commit (§7.2).
/// </summary>
internal sealed class PublishOrchestrator : IPublishService, IDisposable
{
    /// <summary>How often a publish starts again because another node wrote the same parts since its check.</summary>
    public const int MaxAttempts = 3;

    private readonly IDraftRepository _drafts;
    private readonly DraftService _draftService;
    private readonly IConfigObjectTypeRegistry _types;
    private readonly Dictionary<string, IConfigApplier> _appliers;
    private readonly IPublishStore _store;
    private readonly IConfigPublishedSink? _sink;
    private readonly IConfigAudit? _audit;
    private readonly IConfigurationRevisions? _revisions;
    private readonly TimeProvider _time;
    private readonly ILogger<PublishOrchestrator> _logger;
    private readonly Meter _meter;
    private readonly Counter<long> _publishes;
    private readonly Histogram<double> _duration;

    public PublishOrchestrator(IDraftRepository drafts, DraftService draftService, IConfigObjectTypeRegistry types, IEnumerable<IConfigApplier> appliers,
        IPublishStore store, TimeProvider time, ILogger<PublishOrchestrator> logger, IConfigPublishedSink? sink = null, IConfigAudit? audit = null,
        IMeterFactory? meters = null, IConfigurationRevisions? revisions = null)
    {
        _drafts = drafts;
        _draftService = draftService;
        _types = types;
        _appliers = appliers.ToDictionary(a => a.Module, StringComparer.Ordinal);
        _store = store;
        _sink = sink;
        _audit = audit;
        _revisions = revisions;
        _time = time;
        _logger = logger;
        _meter = meters?.Create("Watchpoint.Configuration") ?? new Meter("Watchpoint.Configuration");
        _publishes = _meter.CreateCounter<long>("watchpoint.config.publishes", "{publishes}", "Publishes, by outcome.");
        _duration = _meter.CreateHistogram<double>("watchpoint.config.publish.duration", "ms", "Duration of successful publishes.");
    }

    /// <summary>The node that publishes (in <c>config.published</c>).</summary>
    public Guid? Node { get; init; }

    public async Task<Result<long>> PublishAsync(ChangeSet changeSet, UserId actor, string? comment, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(changeSet);
        var started = _time.GetTimestamp();
        var result = await PublishCoreAsync(changeSet, actor, comment, ct).ConfigureAwait(false);
        var outcome = result.IsSuccess ? "published" : result.Error.Code.Value switch
        {
            ConfigurationErrors.PublishFailed => "failed",
            ConfigurationErrors.PublishConflict => "conflict",
            ConfigurationErrors.PublishInvalid => "invalid",
            _ => "rejected",
        };
        _publishes.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
        if (result.IsSuccess)
        {
            _duration.Record(_time.GetElapsedTime(started).TotalMilliseconds);
        }
        else if (outcome != "failed")
        {
            ConfigurationLog.Rejected(_logger, changeSet.Draft.Value, result.Error.Code.Value);
        }

        return result;
    }

    public void Dispose() => _meter.Dispose();

    private async Task<Result<long>> PublishCoreAsync(ChangeSet changeSet, UserId actor, string? comment, CancellationToken ct)
    {
        // Every module must be able to apply its entries, before anything is locked.
        foreach (var entry in changeSet.Entries)
        {
            if (_types.Find(entry.Ref.Type) is not { } type)
            {
                return Error.Create(ErrorKind.Validation, ConfigurationErrors.EntryInvalid, ("reason", "unknown_type"), ("type", entry.Ref.Type));
            }

            if (!_appliers.ContainsKey(type.Module))
            {
                return Error.Create(ErrorKind.Unprocessable, ConfigurationErrors.PublishNotSupported, ("type", type.Type), ("module", type.Module));
            }
        }

        // A draft somebody publishes, or that is not there to be published, needs no wait for the lock.
        if ((await FindAsync(changeSet, ct).ConfigureAwait(false)).TryGetValue(out _, out var early) is false)
        {
            return early;
        }

        IPublishTransaction transaction;
        try
        {
            // Step 1: one publish at a time per site, until everything after the commit is done.
            transaction = await _store.BeginAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The draft is as it was.
            ConfigurationLog.Failed(_logger, ex, changeSet.Draft.Value, ex.GetType().Name);
            return Error.Create(ErrorKind.Internal, ConfigurationErrors.PublishFailed, ("draftId", changeSet.Draft.Value), ("reason", ex.GetType().Name));
        }

        await using var held = transaction.ConfigureAwait(false);
        if (!(await FindAsync(changeSet, ct).ConfigureAwait(false)).TryGetValue(out var draft, out var gone))
        {
            return gone;
        }

        // Publishing only while the lock is held: whoever finds it so and gets the lock knows that nobody works on it (PublishRecovery).
        var publishing = draft with
        {
            Status = DraftStatus.Publishing,
            PublishAt = changeSet.Scheduled ? draft.PublishAt : null,
            Approval = changeSet.Approval,
            UpdatedAt = _time.GetUtcNow(),
            Version = draft.Version + 1,
        };
        if (!await _drafts.TryReplaceAsync(publishing, draft.Version, null, ct).ConfigureAwait(false))
        {
            return ConfigurationErrors.VersionConflict(draft.Version, (await _drafts.GetAsync(draft.Id, ct).ConfigureAwait(false))?.Version ?? -1);
        }

        IPublishRevisions? revisions = null;
        ConfigApplyContext? prepared = null;
        var modules = ByModule(changeSet.Entries);
        var applied = new List<(IConfigApplier Applier, IReadOnlyList<AppliedEntry> Entries)>();
        var committed = false;
        try
        {
            ConfigApplyContext context;
            List<AppliedEntry> all;
            ConfigVersion row;
            for (var attempt = 1; ; attempt++)
            {
                // Step 1 (cont.): on a node that knows what the others changed (§7.2).
                if (_revisions is not null)
                {
                    try
                    {
                        revisions = await _revisions.CatchUpAsync([.. modules.Select(m => m.Module)], ct).ConfigureAwait(false);
                    }
                    catch (ConfigurationNotCurrentException ex)
                    {
                        ConfigurationLog.NotCurrent(_logger, ex, draft.Id.Value, ex.Part);
                        await ReopenAsync(publishing, [], ct).ConfigureAwait(false);
                        return StorageErrors.Unavailable("configuration");
                    }
                }

                // Step 2: validate again against the live configuration as it is now.
                var problems = await _draftService.ValidateAllAsync(changeSet.Entries, actor, null, ct, draft.Rollback is not null).ConfigureAwait(false);
                var errors = problems.Count(p => p.Severity == ProblemSeverity.Error);
                if (errors > 0)
                {
                    await ReopenAsync(publishing, problems, ct).ConfigureAwait(false);
                    return PublishRefusal.Of(draft.Id, problems);
                }

                // Step 3: the base version of every update and delete is still the live one.
                var conflicts = await ConflictsAsync(changeSet.Entries, ct).ConfigureAwait(false);
                if (conflicts.Count > 0)
                {
                    await ReopenAsync(publishing, problems, ct).ConfigureAwait(false);
                    return Error.Create(ErrorKind.Conflict, ConfigurationErrors.PublishConflict, ("draftId", draft.Id.Value), ("count", conflicts.Count),
                        ("objects", conflicts));
                }

                // Steps 4–5: every module in catalogue order, then the version row, in one transaction.
                var version = await transaction.NextVersionAsync(ct).ConfigureAwait(false);
                prepared = context = new ConfigApplyContext(actor, changeSet.Id, version, comment, draft.Id) { Entries = changeSet.Entries };
                Error? refused = null;
                Exception? failure = null;
                try
                {
                    refused = await PrepareAsync(modules, applied, transaction, context, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (revisions is not null && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
                {
                    failure = ex;
                }

                all = [.. applied.SelectMany(a => a.Entries)];
                row = new ConfigVersion(version, _time.GetUtcNow(), actor, comment, draft.Id, Summary(all));
                if (refused is null && failure is null)
                {
                    await transaction.WriteAsync(new VersionRecord(row, changeSet.Id, all, Inverse(all), Diff(all)), ct).ConfigureAwait(false);

                    // The last question before the commit: what the modules wrote is locked from their first write on, so nobody can come in between now.
                    if (revisions is null || await revisions.AreCurrentAsync(transaction.Connection, transaction.Transaction, ct).ConfigureAwait(false))
                    {
                        await transaction.CommitAsync(ct).ConfigureAwait(false);
                        committed = true;
                        break;
                    }
                }

                await AbortAsync(applied, context).ConfigureAwait(false);
                var wrote = refused is null && failure is null;
                if (wrote || await HaveMovedAsync(revisions, ct).ConfigureAwait(false))
                {
                    // Somebody wrote the same parts since the check: everything again, on what is stored now. The publish lock is held all the time.
                    await transaction.RollbackAsync().ConfigureAwait(false);
                    revisions!.Dispose();
                    revisions = null;
                    ConfigurationLog.PublishAgain(_logger, draft.Id.Value, attempt);
                    if (attempt < MaxAttempts)
                    {
                        await transaction.BeginAgainAsync(ct).ConfigureAwait(false);
                        continue;
                    }

                    await ReopenAsync(publishing, problems, ct).ConfigureAwait(false);
                    return Error.Create(ErrorKind.Conflict, ConfigurationErrors.PublishConflict, ("draftId", draft.Id.Value), ("count", 0), ("objects", Array.Empty<string>()));
                }

                if (failure is not null)
                {
                    return await FailAsync(publishing, transaction, failure.GetType().Name, failure, ct).ConfigureAwait(false);
                }

                if (refused!.Kind == ErrorKind.Conflict)
                {
                    // Something changed since the validation: the draft is not wrong for good, it is open again with what stands in its way now.
                    await transaction.RollbackAsync().ConfigureAwait(false);
                    await ReopenAsync(publishing, await ProblemsNowAsync(changeSet.Entries, actor, refused, draft.Rollback is not null, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                    return refused;
                }

                return await FailAsync(publishing, transaction, refused.Code.Value, null, ct).ConfigureAwait(false);
            }

            // Step 6: after the commit. The audit comes first and depends on nothing else: neither on the modules or WP_CFG, nor on the caller still waiting.
            await AuditAsync(row, changeSet.Approval, draft.Rollback, all).ConfigureAwait(false);
            await CompleteAsync(applied, context, revisions, ct).ConfigureAwait(false);
            revisions?.Dispose();
            revisions = null;
            await AnnounceAsync(row, all, actor).ConfigureAwait(false);
            await FinishAsync(publishing, row.Version).ConfigureAwait(false);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                var summary = string.Join(", ", row.Summary.Select(s => s.Key + "=" + s.Value));
                ConfigurationLog.Published(_logger, draft.Id.Value, row.Version, actor.Value, summary);
            }
            return row.Version;
        }
        catch (Exception ex) when (!committed && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
        {
            // Step 7: rolled back, nothing applied.
            if (prepared is not null)
            {
                await AbortAsync(applied, prepared).ConfigureAwait(false);
            }

            return await FailAsync(publishing, transaction, ex.GetType().Name, ex, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!committed)
        {
            if (prepared is not null)
            {
                await AbortAsync(applied, prepared).ConfigureAwait(false);
            }

            await FailAsync(publishing, transaction, "cancelled", null, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            revisions?.Dispose();
        }
    }

    /// <summary>
    /// Makes up for what follows the commit of a publish whose node is gone (spec CFG §7.1): the modules of this node reload, and the record, the audit
    /// and the end of the draft follow. The caller holds the publish lock. A node that stopped between two of the steps did the first ones already:
    /// the record or the audit then exists twice, with the same version, rather than not at all.
    /// </summary>
    internal async Task ResumeAsync(Draft publishing, VersionRecord record, CancellationToken ct)
    {
        await AuditAsync(record.Version, publishing.Approval, publishing.Rollback, record.Entries).ConfigureAwait(false);
        var modules = record.Entries.GroupBy(e => _types.Find(e.Ref.Type)?.Module ?? string.Empty, StringComparer.Ordinal).ToList();

        // This node follows the version of the other one as any write (§7.2). Nothing else reads the same modules while they reload here.
        using var revisions = await FollowAsync([.. modules.Select(m => m.Key)], record.Version.Version, ct).ConfigureAwait(false);
        foreach (var module in modules)
        {
            if (!_appliers.TryGetValue(module.Key, out var applier))
            {
                continue;
            }

            try
            {
                await applier.ReloadAsync([.. module.Select(e => e.Ref)], ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ConfigurationLog.ReloadFailed(_logger, ex, module.Key, record.Version.Version);
            }
        }

        await AnnounceAsync(record.Version, record.Entries, record.Version.Author).ConfigureAwait(false);
        await FinishAsync(publishing, record.Version.Version).ConfigureAwait(false);
    }

    private async Task<IPublishRevisions?> FollowAsync(IReadOnlyCollection<string> modules, long version, CancellationToken ct)
    {
        try
        {
            return _revisions is null ? null : await _revisions.CatchUpAsync(modules, ct).ConfigureAwait(false);
        }
        catch (ConfigurationNotCurrentException ex)
        {
            ConfigurationLog.ReloadFailed(_logger, ex, ex.Part, version);
            return null;
        }
    }

    /// <summary>The draft of a change set, when it is still the one to publish.</summary>
    private async Task<Result<Draft>> FindAsync(ChangeSet changeSet, CancellationToken ct)
    {
        if (await _drafts.GetAsync(changeSet.Draft, ct).ConfigureAwait(false) is not { } draft)
        {
            return ConfigurationErrors.NotFound(changeSet.Draft.Value);
        }

        if (draft.Status == DraftStatus.Publishing)
        {
            return Error.Create(ErrorKind.Conflict, ConfigurationErrors.PublishInProgress, ("draftId", draft.Id.Value));
        }

        if (draft.Status != (changeSet.Scheduled ? DraftStatus.Scheduled : DraftStatus.Open))
        {
            return ConfigurationErrors.NotOpen(draft.Id.Value, draft.Status.ToString());
        }

        return draft.Version == changeSet.DraftVersion ? draft : ConfigurationErrors.VersionConflict(changeSet.DraftVersion, draft.Version);
    }

    /// <summary>The last step: the draft is published, and its secrets are gone.</summary>
    private async Task FinishAsync(Draft publishing, long version)
    {
        var published = publishing with { Status = DraftStatus.Published, Problems = [], Approval = null, UpdatedAt = _time.GetUtcNow(), Version = publishing.Version + 1 };
        await _drafts.TryReplaceAsync(published, publishing.Version, null, CancellationToken.None).ConfigureAwait(false);
        await DeleteSecretsAsync(publishing.Id, version).ConfigureAwait(false);
    }

    /// <summary>Every module writes its entries in the transaction. The modules that did are in <paramref name="applied"/>.</summary>
    /// <returns>Why a module refused, or <see langword="null"/>.</returns>
    private async Task<Error?> PrepareAsync(List<(string Module, IReadOnlyList<DraftEntry> Entries)> modules,
        List<(IConfigApplier Applier, IReadOnlyList<AppliedEntry> Entries)> applied, IPublishTransaction transaction, ConfigApplyContext context, CancellationToken ct)
    {
        foreach (var (module, entries) in modules)
        {
            var applier = _appliers[module];
            if (!(await applier.PrepareApplyAsync(entries, transaction.Connection, transaction.Transaction, context, ct).ConfigureAwait(false))
                .TryGetValue(out var done, out var refused))
            {
                return refused;
            }

            applied.Add((applier, done));
        }

        return null;
    }

    /// <summary>Whether another writer may be why the publish did not go through. When that cannot be found out, the first reason counts.</summary>
    private async Task<bool> HaveMovedAsync(IPublishRevisions? revisions, CancellationToken ct)
    {
        try
        {
            return revisions is not null && await revisions.HaveMovedAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            ConfigurationLog.RevisionsUnread(_logger, ex);
            return false;
        }
    }

    /// <summary>Entries grouped by module, modules in catalogue order (first type of each module), entries in change-set order.</summary>
    private List<(string Module, IReadOnlyList<DraftEntry> Entries)> ByModule(IReadOnlyList<DraftEntry> entries)
    {
        var modules = _types.All.Select(t => t.Module).Distinct(StringComparer.Ordinal).ToList();
        var moduleOf = _types.All.ToDictionary(t => t.Type, t => t.Module, StringComparer.Ordinal);
        return [.. modules
            .Select(m => (m, (IReadOnlyList<DraftEntry>)[.. entries.Where(e => moduleOf[e.Ref.Type] == m)]))
            .Where(g => g.Item2.Count > 0)];
    }

    private async Task<List<string>> ConflictsAsync(IReadOnlyList<DraftEntry> entries, CancellationToken ct)
    {
        var conflicts = new List<string>();
        foreach (var entry in entries.Where(e => e.Operation != EntryOperation.Create))
        {
            var live = await _types.Find(entry.Ref.Type)!.LoadAsync(entry.Ref.Id, ct).ConfigureAwait(false);
            if (live?.Version != entry.BaseVersion)
            {
                conflicts.Add(entry.Ref.ToString());
            }
        }

        return conflicts;
    }

    /// <summary>The transaction is (or will be) rolled back: the modules that prepared forget their entries.</summary>
    private async Task AbortAsync(List<(IConfigApplier Applier, IReadOnlyList<AppliedEntry> Entries)> applied, ConfigApplyContext context)
    {
        foreach (var (applier, _) in applied)
        {
            try
            {
                await applier.AbortApplyAsync(context, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ConfigurationLog.Failed(_logger, ex, Guid.Empty, "abort " + applier.Module);
            }
        }

        applied.Clear();
    }

    private async Task CompleteAsync(List<(IConfigApplier Applier, IReadOnlyList<AppliedEntry> Entries)> applied, ConfigApplyContext context,
        IPublishRevisions? revisions, CancellationToken ct)
    {
        foreach (var (applier, entries) in applied)
        {
            try
            {
                await applier.CompleteApplyAsync(entries, context, ct).ConfigureAwait(false);
                revisions?.InForce(applier.Module);
            }
            catch (Exception ex)
            {
                // Self-healing: the committed state is reloaded from the database.
                ConfigurationLog.CompleteFailed(_logger, ex, applier.Module, context.Version);
                try
                {
                    await applier.ReloadAsync([.. entries.Select(e => e.Ref)], CancellationToken.None).ConfigureAwait(false);
                    revisions?.InForce(applier.Module);
                }
                catch (Exception reload)
                {
                    ConfigurationLog.ReloadFailed(_logger, reload, applier.Module, context.Version);
                }
            }
        }
    }

    private async Task AuditAsync(ConfigVersion row, ApprovalInfo? approval, DraftRollback? rollback, IReadOnlyList<AppliedEntry> all)
    {
        try
        {
            if (_audit is not null)
            {
                await _audit.PublishedAsync(row, approval, rollback, all, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            ConfigurationLog.AnnounceFailed(_logger, ex, row.Version);
        }
    }

    private async Task AnnounceAsync(ConfigVersion row, IReadOnlyList<AppliedEntry> all, UserId actor)
    {
        try
        {
            if (_sink is not null)
            {
                var body = new ConfigPublishedBody(row.Version, row.Draft, [.. all.Select(e => new PublishedChange(e.Ref.Type, e.Ref.Id, e.Operation, e.NewVersion))], Node);
                await _sink.AppendAsync(body, actor, row.PublishedAt, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // Committed: the version stands; the other nodes read the configuration, not this record.
            ConfigurationLog.AnnounceFailed(_logger, ex, row.Version);
        }
    }

    /// <summary>The problems of the draft against the configuration as it is now, with at least the one the publish met.</summary>
    private async Task<IReadOnlyList<Problem>> ProblemsNowAsync(IReadOnlyList<DraftEntry> entries, UserId actor, Error refused, bool rollback, CancellationToken ct)
    {
        var problems = await _draftService.ValidateAllAsync(entries, actor, null, ct, rollback).ConfigureAwait(false);
        return problems.Any(p => p.Code == refused.Code.Value)
            ? problems
            : [.. problems, new Problem(ProblemSeverity.Error, refused.Code.Value, refused.Args, null, null, [])];
    }

    /// <summary>The published draft's secrets have been moved to their modules. A failure leaves an unused secret in the vault, never a failed publish.</summary>
    private async Task DeleteSecretsAsync(DraftId draft, long version)
    {
        try
        {
            await _draftService.DeleteSecretsAsync(draft, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ConfigurationLog.DraftSecretsKept(_logger, ex, draft.Value, version);
        }
    }

    private async Task ReopenAsync(Draft publishing, IReadOnlyList<Problem> problems, CancellationToken ct)
    {
        var open = publishing with { Status = DraftStatus.Open, Problems = problems, Approval = null, UpdatedAt = _time.GetUtcNow(), Version = publishing.Version + 1 };
        await _drafts.TryReplaceAsync(open, publishing.Version, null, ct).ConfigureAwait(false);
    }

    private async Task<Result<long>> FailAsync(Draft publishing, IPublishTransaction transaction, string reason, Exception? exception, CancellationToken ct)
    {
        await transaction.RollbackAsync().ConfigureAwait(false);

        ConfigurationLog.Failed(_logger, exception, publishing.Id.Value, reason);
        var problem = new Problem(ProblemSeverity.Error, ConfigurationErrors.PublishFailed, new Dictionary<string, object?> { ["reason"] = reason }, null, null, []);
        var failed = publishing with { Status = DraftStatus.Failed, Problems = [problem], Approval = null, UpdatedAt = _time.GetUtcNow(), Version = publishing.Version + 1 };
        await _drafts.TryReplaceAsync(failed, publishing.Version, null, ct == default ? CancellationToken.None : ct).ConfigureAwait(false);
        return Error.Create(ErrorKind.Internal, ConfigurationErrors.PublishFailed, ("draftId", publishing.Id.Value), ("reason", reason));
    }

    /// <summary>Entries per <c>type:operation</c>.</summary>
    internal static Dictionary<string, int> Summary(IEnumerable<AppliedEntry> entries) =>
        entries.GroupBy(e => e.Ref.Type + ":" + e.Operation.ToString().ToLowerInvariant(), StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

    /// <summary>The entries that undo <paramref name="applied"/> (spec CFG §7.3), in reverse order, based on the versions it produced.</summary>
    internal static List<DraftEntry> Inverse(IReadOnlyList<AppliedEntry> applied) =>
        [.. applied.Reverse().Select(e => e.Operation switch
        {
            EntryOperation.Create => new DraftEntry(Guid.CreateVersion7(), e.Ref, EntryOperation.Delete, e.NewVersion, null, default),
            EntryOperation.Update => new DraftEntry(Guid.CreateVersion7(), e.Ref, EntryOperation.Update, e.NewVersion, e.Before, default),
            _ => new DraftEntry(Guid.CreateVersion7(), e.Ref, EntryOperation.Create, null, e.Before, default),
        })];

    internal static List<DiffEntry> Diff(IReadOnlyList<AppliedEntry> applied) =>
        [.. applied.Select(e => new DiffEntry(e.Ref, e.Operation, JsonDiff.Diff(e.Before, e.After)))];
}
