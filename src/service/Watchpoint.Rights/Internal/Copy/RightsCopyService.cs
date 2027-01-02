using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Watchpoint.Audit.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Contracts.RightsCopy;
using Watchpoint.Rights.Internal.Configuration;
using Watchpoint.Rights.Internal.Escalation;
using Watchpoint.Rights.Internal.Evaluation;
using Watchpoint.Rights.Internal.Storage;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Rights.Internal.Copy;

/// <summary>
/// The rights-copy tool (spec RGT §8): previews are kept in memory for 15 minutes; applying publishes one <c>rights.grants</c>
/// entry per changed target, with the other fields (IDN user fields, group memberships), through the CFG quick edit: one
/// configuration version, approval rules apply; undo reverts what that version did to the targets.
/// </summary>
internal sealed class RightsCopyService : IRightsCopyService, IDirectoryRightsMapping, IDisposable
{
    /// <summary>How long a preview can be applied.</summary>
    public static readonly TimeSpan PreviewValidity = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<Guid, PreviewRecord> _previews = new();
    private readonly ConcurrentDictionary<Guid, StoredOperation> _operations = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IGrantStore _grants;
    private readonly ICopyDirectory _users;
    private readonly IUserGroupService _groups;
    private readonly IPermissionCatalogue _catalogue;
    private readonly IRegistryReader _registry;
    private readonly EscalationGuard _guard;
    private readonly IRightsPersistence _persistence;
    private readonly Func<IQuickEdit?> _quickEdit;
    private readonly Func<IVersionService?> _versions;
    private readonly CopyDocuments? _documents;
    private readonly IAuditSink? _audit;
    private readonly RightsAudit _changes;
    private readonly TimeProvider _time;
    private readonly ILogger<RightsCopyService> _logger;

    public RightsCopyService(IGrantStore grants, ICopyDirectory users, IUserGroupService groups, IPermissionCatalogue catalogue, IRegistryReader registry,
        EscalationGuard guard, IRightsPersistence persistence, Func<IQuickEdit?> quickEdit, Func<IVersionService?> versions, IAuditSink? audit, TimeProvider time,
        ILogger<RightsCopyService> logger, IConfigObjectTypeRegistry? types = null, RightsAudit? changes = null)
    {
        _grants = grants;
        _users = users;
        _groups = groups;
        _catalogue = catalogue;
        _registry = registry;
        _guard = guard;
        _persistence = persistence;
        _quickEdit = quickEdit;
        _versions = versions;
        _documents = types is null ? null : new CopyDocuments(types);
        _audit = audit;
        _changes = changes ?? new RightsAudit(time, NullLogger<RightsAudit>.Instance);
        _time = time;
        _logger = logger;
    }

    /// <summary>Raised after an operation is stored (the drift cache listens).</summary>
    public event EventHandler? OperationsChanged;

    public void Dispose() => _gate.Dispose();

    public IReadOnlyCollection<StoredOperation> Operations => (IReadOnlyCollection<StoredOperation>)_operations.Values;

    public StoredOperation? FindOperation(Guid id) => _operations.GetValueOrDefault(id);

    public async Task LoadAsync(CancellationToken ct)
    {
        // Operations are only added and changed, never deleted.
        foreach (var op in await _persistence.LoadOperationsAsync(ct).ConfigureAwait(false))
        {
            _operations[op.Operation.Id] = op;
        }

        OperationsChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task<Result<CopyPreview>> PreviewAsync(CopyRequest request, UserId actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var allowed = _guard.RequireEditRights(actor);
        if (!allowed.IsSuccess)
        {
            return Task.FromResult<Result<CopyPreview>>(allowed.Error);
        }

        var built = Build(request, actor);
        if (!built.TryGetValue(out var record, out var error))
        {
            return Task.FromResult<Result<CopyPreview>>(error);
        }

        foreach (var expired in _previews.Where(p => p.Value.ExpiresAt <= _time.GetUtcNow()).Select(p => p.Key).ToList())
        {
            _previews.TryRemove(expired, out _);
        }

        _previews[record.Preview.PreviewId] = record;
        return Task.FromResult<Result<CopyPreview>>(record.Preview);
    }

    public async Task<Result<CopyOperation>> ApplyAsync(Guid previewId, UserId actor, string? reason, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_previews.TryGetValue(previewId, out var record) || record.ExpiresAt <= _time.GetUtcNow())
            {
                _previews.TryRemove(previewId, out _);
                return RightsErrors.CopyPreviewExpired();
            }

            if (record.Actor != actor)
            {
                return CommonErrors.Forbidden(EscalationGuard.EditRights);
            }

            var allowed = _guard.RequireEditRights(actor);
            if (!allowed.IsSuccess)
            {
                await _changes.RefusedAsync(actor, null, allowed.Error, "copy").ConfigureAwait(false);
                return allowed.Error;
            }

            var stale = record.Fingerprints.Count(f => Fingerprint(f.Key) != f.Value);
            if (stale > 0)
            {
                return RightsErrors.CopyStalePreview(stale);
            }

            var comment = reason ?? record.Preview.Request.Reason;
            var entries = record.Plans.Where(p => p.Value.Grants is not null).Select(p => Entry(p.Key, p.Value.Grants!)).ToList();
            var (fieldEntries, direct) = await FieldEntriesAsync(record.Plans, ct).ConfigureAwait(false);
            entries.AddRange(fieldEntries);
            var published = await PublishAsync(entries, actor, comment, ct).ConfigureAwait(false);
            if (!published.TryGetValue(out var outcome, out var error))
            {
                return error;
            }

            var failures = await WriteFieldsAsync(record.OperationId, direct, actor, ct).ConfigureAwait(false);
            _previews.TryRemove(previewId, out _);
            var request = record.Preview.Request with { Reason = comment };
            var op = new CopyOperation(record.OperationId, request, actor, _time.GetUtcNow(), outcome.Version, record.Preview.Targets, null, null, outcome.Draft,
                failures.Count > 0 ? failures : null);
            await StoreAsync(new StoredOperation(op, record.Given), ct).ConfigureAwait(false);
            var changedTargets = op.Applied.Count(t => t.HasChanges);
            RightsLog.CopyApplied(_logger, op.Id, actor.Value, changedTargets, record.Preview.TotalAdded, record.Preview.TotalRemoved, record.Preview.TotalChanged);
            await AuditAsync("rights.copyApplied", op, comment, ct).ConfigureAwait(false);
            return op;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<Result<CopyOperation>> UndoAsync(Guid operationId, UserId actor, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (FindOperation(operationId) is not { } stored)
            {
                return RightsErrors.CopyNotFound(operationId);
            }

            var op = stored.Operation;
            if (op.UndoneBy is not null || op.UndoOf is not null)
            {
                return RightsErrors.CopyAlreadyUndone(operationId);
            }

            var changed = op.Applied.Where(t => t.Status == TargetStatus.Included && t.Grants.Count > 0).Select(t => t.User).ToHashSet();
            var withFields = op.Applied.Where(t => t.Status == TargetStatus.Included && t.Fields.Count > 0).Select(t => t.User).ToHashSet();
            foreach (var user in changed.Union(withFields))
            {
                var edit = _guard.CanEdit(actor, user);
                if (!edit.IsSuccess)
                {
                    await _changes.RefusedAsync(actor, user, edit.Error, "copy").ConfigureAwait(false);
                    return edit.Error;
                }
            }

            var entries = new List<EntryRequest>();
            var applied = new List<TargetPreview>();
            if (changed.Count > 0 || (withFields.Count > 0 && op.ConfigVersion != 0))
            {
                // Only versions that were published can be undone; a copy waiting for approval has none yet.
                if (op.ConfigVersion == 0 || _versions() is not { } versions)
                {
                    return RightsErrors.CopyUndoConflict(changed.Union(withFields).Count());
                }

                var detail = await versions.GetAsync(op.ConfigVersion, ct).ConfigureAwait(false);
                if (!detail.TryGetValue(out var version, out var error))
                {
                    return error;
                }

                var ofOperation = version.Entries.Where(e => e.Ref.Type == GrantsObjectType.TypeName && changed.Contains(UserId.From(e.Ref.Id))).ToList();
                var conflicts = ofOperation.Count(e => !SameIdentities(_grants.GetGrants(UserId.From(e.Ref.Id)), Parse(e.After, UserId.From(e.Ref.Id))));
                var fields = CopyDocuments.Covers(version.Entries)
                    ? op.Applied.Where(t => withFields.Contains(t.User)).ToDictionary(t => t.User, t => (IReadOnlyList<FieldDiff>)[.. t.Fields.Select(f => new FieldDiff(f.Field, f.After, f.Before))])
                    : [];
                var (fieldEntries, fieldConflicts) = _documents is null ? ([], 0)
                    : await _documents.UndoAsync(version.Entries, withFields, ct).ConfigureAwait(false);
                conflicts += fieldConflicts;
                if (conflicts > 0)
                {
                    return RightsErrors.CopyUndoConflict(conflicts);
                }

                foreach (var e in ofOperation)
                {
                    var user = UserId.From(e.Ref.Id);
                    var current = _grants.GetGrants(user);
                    var before = Parse(e.Before, user);
                    entries.Add(Entry(user, before));
                    applied.Add(new TargetPreview(user, _users.Find(user)?.DisplayName ?? string.Empty, TargetStatus.Included, null, CopyEngine.Diff(current, before),
                        fields.GetValueOrDefault(user) ?? [], []));
                }

                entries.AddRange(fieldEntries);
                applied.AddRange(fields.Where(f => applied.All(a => a.User != f.Key))
                    .Select(f => new TargetPreview(f.Key, _users.Find(f.Key)?.DisplayName ?? string.Empty, TargetStatus.Included, null, [], f.Value, [])));
            }

            var published = await PublishAsync(entries, actor, "Undo rights copy " + operationId.ToString("D"), ct).ConfigureAwait(false);
            if (!published.TryGetValue(out var outcome, out var publishError))
            {
                return publishError;
            }

            var undo = new CopyOperation(Guid.NewGuid(), op.Request, actor, _time.GetUtcNow(), outcome.Version, applied, null, op.Id, outcome.Draft);
            await StoreAsync(new StoredOperation(undo, []), ct).ConfigureAwait(false);
            await StoreAsync(stored with { Operation = op with { UndoneBy = undo.Id } }, ct).ConfigureAwait(false);
            RightsLog.CopyUndone(_logger, op.Id, actor.Value);
            await AuditAsync("rights.copyUndone", undo, null, ct).ConfigureAwait(false);
            return undo;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<Result<CopyPreview>> PreviewReapplyAsync(Guid operationId, UserId actor, CancellationToken ct) =>
        FindOperation(operationId) is { } stored
            ? await PreviewAsync(stored.Operation.Request, actor, ct).ConfigureAwait(false)
            : RightsErrors.CopyNotFound(operationId);

    public Task<Page<CopyOperation>> HistoryAsync(CopyHistoryQuery query, PageRequest page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(page);
        var skip = page.Cursor is { } cursor && int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var offset) ? offset : 0;
        var items = _operations.Values.Select(s => s.Operation)
            .Where(o => query.User is not { } u || o.Request.Source == u || o.Applied.Any(t => t.User == u))
            .Where(o => query.Actor is not { } a || o.Actor == a)
            .Where(o => query.From is not { } from || o.At >= from)
            .Where(o => query.To is not { } to || o.At < to)
            .OrderByDescending(o => o.At).ThenBy(o => o.Id)
            .Skip(skip).Take(page.Limit + 1).ToList();
        var more = items.Count > page.Limit;
        return Task.FromResult(new Page<CopyOperation>([.. items.Take(page.Limit)], more ? (skip + page.Limit).ToString(CultureInfo.InvariantCulture) : null));
    }

    public Task<Result<UserComparison>> CompareAsync(UserId a, UserId b, CancellationToken ct)
    {
        if (_users.Find(a) is not { } ua)
        {
            return Task.FromResult<Result<UserComparison>>(RightsErrors.CopySourceUnknown(a));
        }

        if (_users.Find(b) is not { } ub)
        {
            return Task.FromResult<Result<UserComparison>>(RightsErrors.CopySourceUnknown(b));
        }

        var comparison = new UserComparison(a, b, CopyEngine.Compare(_grants.GetGrants(a), _grants.GetGrants(b), _catalogue),
            CopyEngine.CompareFields(ua, ub, GroupsOf(a), GroupsOf(b)));
        return Task.FromResult<Result<UserComparison>>(comparison);
    }

    public async Task<Result<int>> ApplyTemplateAsync(UserId user, UserId? templateUser, Guid providerId, string groupDn, bool groupsComplete, CancellationToken ct)
    {
        // A template that is gone gives nothing: what it gave is taken away, and the caller is told why.
        Error? unknown = null;
        if (templateUser is { } wanted && _users.Find(wanted) is null)
        {
            unknown = RightsErrors.CopySourceUnknown(wanted);
            templateUser = null;
        }

        // At a sign-in nobody can be asked: when another node changed one of the two meanwhile, the grants are calculated again from that.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var now = _time.GetUtcNow();
            var existing = _grants.GetGrants(user);
            var basedOn = new Dictionary<UserId, IReadOnlyList<RightGrant>> { [user] = existing };
            List<RightGrant> copied = [];
            if (templateUser is { } template)
            {
                var given = _grants.GetGrants(template);
                basedOn[template] = given;
                var source = new GrantSource.DirectoryMapping(providerId, groupDn, template);
                copied = [.. given.Select(g => g with { Id = RightGrantId.New(), User = user, Source = source, CreatedAt = now, CreatedBy = template })];
            }

            // A user has one provider: what a mapping of any provider gave before follows the mapping of now.
            var still = copied.Select(GrantIdentity.Canonical).ToHashSet(StringComparer.Ordinal);
            List<RightGrant> kept = groupsComplete
                ? [.. existing.Where(g => g.Source is not GrantSource.DirectoryMapping || still.Contains(GrantIdentity.Canonical(g)))]
                : [.. existing];
            var merged = CopyEngine.Combine(kept, copied, CopyMode.Merge, null, _catalogue);
            var changed = existing.Count - kept.Count + (merged.Count - kept.Count);
            if (changed == 0 || await _grants.TryReplaceAsync(user, merged, basedOn, ct).ConfigureAwait(false))
            {
                await _changes.GrantsChangedAsync(null, user, existing, merged, "directory").ConfigureAwait(false);
                return unknown is null ? changed : unknown;
            }
        }

        return StorageErrors.ConcurrencyConflict("grants");
    }

    private static bool SameIdentities(IReadOnlyList<RightGrant> a, IReadOnlyList<RightGrant> b) =>
        a.Select(GrantIdentity.Canonical).ToHashSet(StringComparer.Ordinal).SetEquals(b.Select(GrantIdentity.Canonical));

    private static IReadOnlyList<RightGrant> Parse(System.Text.Json.JsonElement? content, UserId user) =>
        content is { } c && GrantsObjectType.TryParse(c, user, out var grants, out _) ? grants : [];

    private Result<PreviewRecord> Build(CopyRequest request, UserId actor)
    {
        if (_users.Find(request.Source) is not { } source)
        {
            return RightsErrors.CopySourceUnknown(request.Source);
        }

        var ids = new List<UserId>();
        var seen = new HashSet<UserId>();
        foreach (var u in request.TargetUsers.Where(seen.Add))
        {
            ids.Add(u);
        }

        foreach (var groupId in request.TargetGroups)
        {
            if (!_groups.Get(groupId).TryGetValue(out var group, out var error))
            {
                return error;
            }

            ids.AddRange(group.Members.Where(seen.Add));
        }

        if (ids.Count > RightsErrors.MaxCopyTargets)
        {
            return RightsErrors.CopyTooManyTargets(ids.Count);
        }

        var operationId = Guid.NewGuid();
        var now = _time.GetUtcNow();
        var translator = new ScopeTranslator(request.ScopeTranslation, _registry);
        var copied = new List<RightGrant>();
        var skipped = new List<SkippedGrant>();
        var given = new HashSet<string>(StringComparer.Ordinal);
        if (request.What.HasFlag(CopyWhat.Grants))
        {
            foreach (var g in _grants.GetGrants(source.Id))
            {
                if (!translator.TryTranslate(g.Scope, out var scope))
                {
                    skipped.Add(new SkippedGrant(g, RightsErrors.CopyScopeNotTranslatableCode));
                    continue;
                }

                var t = g with
                {
                    Id = RightGrantId.New(),
                    Scope = scope,
                    Source = new GrantSource.CopiedFrom(source.Id, operationId, now, source.Kind == UserKind.Template),
                    CreatedAt = now,
                    CreatedBy = actor,
                };
                if (_guard.Reason(actor, t) is not null)
                {
                    skipped.Add(new SkippedGrant(t, RightsErrors.CopyActorLacksPermissionCode));
                }
                else if (given.Add(GrantIdentity.Canonical(t)))
                {
                    copied.Add(t);
                }
            }
        }

        var sourceGroups = GroupsOf(source.Id);
        var identities = new IdentityCache();
        var targets = new List<TargetPreview>();
        var plans = new Dictionary<UserId, TargetPlan>();
        var fingerprints = new Dictionary<UserId, string>();
        // U8 (spec IDN §3): only an administrator changes an administrator (break-glass is one), so a non-administrator's
        // copy always leaves them out, whatever the exclusion says.
        var skipAdministrators = request.Exclusions.SkipAdministrators || _users.Find(actor) is not { Administrator: true };
        foreach (var id in ids)
        {
            var user = _users.Find(id);
            var skip = user is null ? RightsErrors.CopyTargetUnknownCode
                : id == source.Id ? RightsErrors.CopyTargetIsSourceCode
                : id == actor ? RightsErrors.SelfChangeForbiddenCode
                : user.Administrator && skipAdministrators ? RightsErrors.CopyTargetAdministratorCode
                : !user.Enabled && request.Exclusions.SkipDisabled ? RightsErrors.CopyTargetDisabledCode
                : null;
            if (skip is not null)
            {
                targets.Add(new TargetPreview(id, user?.DisplayName ?? string.Empty, TargetStatus.Skipped, skip, [], [], []));
                continue;
            }

            var existing = _grants.GetGrants(id);
            var mine = copied.Select(c => identities.Same(c with { Id = RightGrantId.New(), User = id }, c)).ToList();
            var after = CopyEngine.Combine(existing, mine, request.Mode, request.Exclusions.KeepManualGrantsFor, _catalogue, identities.Of);
            var diffs = CopyEngine.Diff(existing, after, identities.Of);
            var targetGroups = GroupsOf(id);
            var (fields, update, join, leave) = CopyEngine.Fields(source, user!, sourceGroups, targetGroups, request.What, request.Mode);
            targets.Add(new TargetPreview(id, user!.DisplayName, TargetStatus.Included, null, diffs, fields, skipped));
            plans[id] = new TargetPlan(diffs.Count > 0 ? after : null, update, join, leave);
            fingerprints[id] = CopyEngine.Fingerprint(existing, user, targetGroups);
        }

        var included = targets.Where(t => t.Status == TargetStatus.Included).ToList();
        var warnings = translator.Warnings.Concat(CopyEngine.Warnings(included, _catalogue)).ToList();
        var preview = new CopyPreview(Guid.NewGuid(), request, targets,
            included.Sum(t => t.Grants.Count(g => g.Kind == DiffKind.Added)),
            included.Sum(t => t.Grants.Count(g => g.Kind == DiffKind.Removed)),
            included.Sum(t => t.Grants.Count(g => g.Kind == DiffKind.Changed)),
            warnings);
        return new PreviewRecord(preview, operationId, actor, now + PreviewValidity, plans, fingerprints, [.. given]);
    }

    private HashSet<UserGroupId> GroupsOf(UserId user) => [.. _groups.List().Where(g => g.Members.Contains(user)).Select(g => g.Id)];

    private string Fingerprint(UserId user) => CopyEngine.Fingerprint(_grants.GetGrants(user), _users.Find(user), GroupsOf(user));

    private EntryRequest Entry(UserId user, IReadOnlyList<RightGrant> grants)
    {
        var current = GrantsObjectType.VersionOf(_grants.GetGrants(user));
        var reference = new ConfigObjectRef(GrantsObjectType.TypeName, user.Value);
        return current == 0 ? new EntryRequest(reference, EntryOperation.Create, null, GrantsObjectType.ToContent(grants))
            : grants.Count == 0 ? new EntryRequest(reference, EntryOperation.Delete, current, null)
            : new EntryRequest(reference, EntryOperation.Update, current, GrantsObjectType.ToContent(grants));
    }

    private async Task<Result<(long Version, DraftId? Draft)>> PublishAsync(List<EntryRequest> entries, UserId actor, string? comment, CancellationToken ct)
    {
        if (entries.Count == 0)
        {
            return (0L, (DraftId?)null);
        }

        if (_quickEdit() is not { } quickEdit)
        {
            return CommonErrors.Unavailable("configuration");
        }

        var result = await quickEdit.ApplyAsync(entries, actor, comment, ct).ConfigureAwait(false);
        if (!result.TryGetValue(out var done, out var error))
        {
            return error;
        }

        return done.Status switch
        {
            QuickEditStatus.Published => (done.Version ?? 0L, (DraftId?)null),
            QuickEditStatus.AwaitingApproval => (0L, (DraftId?)done.Draft),
            _ => Error.Create(ErrorKind.Unprocessable, ConfigurationErrors.PublishInvalid,
                ("errors", done.Problems.Count(p => p.Severity == ProblemSeverity.Error)), ("draftId", done.Draft.Value)),
        };
    }

    /// <summary>The user fields and group memberships of the plans as entries of the copy's version, and the plans that cannot be published.</summary>
    private async Task<(List<EntryRequest> Entries, IReadOnlyDictionary<UserId, TargetPlan> Direct)> FieldEntriesAsync(IReadOnlyDictionary<UserId, TargetPlan> plans, CancellationToken ct)
    {
        List<EntryRequest> entries = [];
        Dictionary<UserId, TargetPlan> direct = [];
        foreach (var (user, plan) in plans)
        {
            // The break-glass account is not published (IDN §11).
            var publishUser = _documents?.HasUsers == true && _users.Find(user) is not { Kind: UserKind.BreakGlass };
            if (publishUser && plan.Update is { } update && await _documents!.UserAsync(user, update, ct).ConfigureAwait(false) is { } entry)
            {
                entries.Add(entry);
            }

            var publishGroups = _documents?.HasGroups == true;
            direct[user] = new TargetPlan(null, publishUser ? null : plan.Update, publishGroups ? [] : plan.JoinGroups, publishGroups ? [] : plan.LeaveGroups);
        }

        if (_documents?.HasGroups == true)
        {
            foreach (var group in plans.Values.SelectMany(p => p.JoinGroups.Concat(p.LeaveGroups)).Distinct().OrderBy(g => g.Value))
            {
                if (await _documents.GroupAsync(group.Value, [.. plans.Where(p => p.Value.JoinGroups.Contains(group)).Select(p => p.Key.Value)],
                    [.. plans.Where(p => p.Value.LeaveGroups.Contains(group)).Select(p => p.Key.Value)], ct).ConfigureAwait(false) is { } entry)
                {
                    entries.Add(entry);
                }
            }
        }

        return (entries, direct);
    }

    /// <summary>
    /// Writes the user fields and group memberships that are not published: on a node without these object types, and those of the break-glass
    /// account. Each write is retried once on a version conflict, from a fresh read; what still fails is logged (2812) and returned.
    /// </summary>
    private async Task<List<FieldWriteFailure>> WriteFieldsAsync(Guid operation, IReadOnlyDictionary<UserId, TargetPlan> plans, UserId actor, CancellationToken ct)
    {
        var failures = new List<FieldWriteFailure>();
        foreach (var (user, plan) in plans.Where(p => p.Value.Update is not null))
        {
            Result result = CommonErrors.NotFound("user", user.Value.ToString("D"));
            for (var attempt = 0; attempt < 2 && _users.Find(user) is { } current; attempt++)
            {
                result = await _users.UpdateAsync(user, plan.Update!, current.Version, actor, ct).ConfigureAwait(false);
                if (result.IsSuccess || !IsVersionConflict(result.Error))
                {
                    break;
                }
            }

            if (!result.IsSuccess)
            {
                RightsLog.CopyFieldsFailed(_logger, operation, user.Value, result.Error.Code.Value);
                failures.Add(new FieldWriteFailure("user", user.Value, result.Error.Code.Value));
            }
        }

        var joins = plans.SelectMany(p => p.Value.JoinGroups.Select(g => (Group: g, User: p.Key, Join: true)));
        var leaves = plans.SelectMany(p => p.Value.LeaveGroups.Select(g => (Group: g, User: p.Key, Join: false)));
        foreach (var changes in joins.Concat(leaves).GroupBy(c => c.Group))
        {
            Result result = RightsErrors.GroupNotFound(changes.Key);
            for (var attempt = 0; attempt < 2 && _groups.Get(changes.Key).TryGetValue(out var group, out _); attempt++)
            {
                var members = group.Members.ToList();
                members.RemoveAll(m => changes.Any(c => !c.Join && c.User == m));
                members.AddRange(changes.Where(c => c.Join && !members.Contains(c.User)).Select(c => c.User));
                var updated = await _groups.UpdateAsync(group.Id, new UserGroupUpdate(Members: members), group.Version, actor, ct).ConfigureAwait(false);
                result = updated.IsSuccess ? Result.Success() : updated.Error;
                if (result.IsSuccess || !IsVersionConflict(result.Error))
                {
                    break;
                }
            }

            if (!result.IsSuccess)
            {
                RightsLog.CopyFieldsFailed(_logger, operation, changes.Key.Value, result.Error.Code.Value);
                failures.Add(new FieldWriteFailure("group", changes.Key.Value, result.Error.Code.Value));
            }
        }

        return failures;
    }

    private static bool IsVersionConflict(Error error) => error.Code == CommonErrorCodes.VersionConflict;

    private async Task StoreAsync(StoredOperation stored, CancellationToken ct)
    {
        await _persistence.SaveOperationAsync(stored, ct).ConfigureAwait(false);
        _operations[stored.Operation.Id] = stored;
        OperationsChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task AuditAsync(string action, CopyOperation op, string? reason, CancellationToken ct)
    {
        if (_audit is null)
        {
            return;
        }

        var display = _users.Find(op.Actor)?.DisplayName ?? "user";
        IReadOnlyList<AuditObjectRef> objects = [new AuditObjectRef("user", op.Request.Source.Value), .. op.Applied.Where(t => t.HasChanges).Select(t => new AuditObjectRef("user", t.User.Value, t.DisplayName))];
        var details = System.Text.Json.JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["operationId"] = op.Id.ToString("D"),
            ["configVersion"] = op.ConfigVersion,
            ["undoOf"] = op.UndoOf?.ToString("D"),
            ["added"] = op.Applied.Sum(t => t.Grants.Count(g => g.Kind == DiffKind.Added)),
            ["removed"] = op.Applied.Sum(t => t.Grants.Count(g => g.Kind == DiffKind.Removed)),
            ["changed"] = op.Applied.Sum(t => t.Grants.Count(g => g.Kind == DiffKind.Changed)),
            ["fieldFailures"] = op.FieldFailures?.Count ?? 0,
        });
        await _audit.WriteAsync(new AuditRecord(new AuditAction(action), AuditOutcome.Success, AuditActor.User(op.Actor.Value, display), objects, reason, details,
            AuditSeverity.Sensitive, op.Id, op.At), ct).ConfigureAwait(false);
    }

    private sealed record PreviewRecord(CopyPreview Preview, Guid OperationId, UserId Actor, DateTimeOffset ExpiresAt, IReadOnlyDictionary<UserId, TargetPlan> Plans,
        IReadOnlyDictionary<UserId, string> Fingerprints, IReadOnlyList<string> Given);
}
