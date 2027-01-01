using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Validation;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Configuration.Internal.Drafts;

/// <summary>
/// Drafts (spec CFG §5–§6). A draft is only ever changed from the version the editor read: the store replaces it when its
/// version is still that one, so two editors cannot overwrite each other. Nothing here touches the live configuration.
/// </summary>
internal sealed class DraftService(
    IDraftRepository repository,
    IConfigObjectTypeRegistry types,
    IConfigurationAuthorizer authorizer,
    DraftSecrets secrets,
    DraftValidator validator,
    ConfigurationSettings settings,
    TimeProvider time,
    ILockService? locks = null,
    IConfigurationRevisions? revisions = null) : IDraftService
{
    /// <summary>Refuses more changes than a draft holds: asked by an import before it does the rest of its work.</summary>
    /// <param name="count">How many changes there are.</param>
    /// <returns><c>config.draft.too_large</c>, or <see langword="null"/>.</returns>
    public Error? TooMany(int count) => count > settings.MaxDraftEntries ? ConfigurationErrors.TooLarge(settings.MaxDraftEntries) : null;

    public async Task<Result<Draft>> CreateAsync(LocalizedName name, UserId owner, CancellationToken ct) =>
        await CreateCoreAsync(name, owner, hidden: false, ct).ConfigureAwait(false);

    public async Task<Result<Draft>> GetAsync(DraftId id, UserId actor, CancellationToken ct) => await VisibleAsync(id, actor, ct).ConfigureAwait(false);

    public async Task<Result<DraftReading>> ReadAsync(DraftId id, UserId reader, CancellationToken ct)
    {
        if ((await VisibleAsync(id, reader, ct).ConfigureAwait(false)).TryGetValue(out var own, out var notFound))
        {
            return new DraftReading(own, 0);
        }

        if (await repository.GetAsync(id, ct).ConfigureAwait(false) is not { Status: DraftStatus.AwaitingApproval } draft || !await MayApproveAsync(reader, ct).ConfigureAwait(false))
        {
            return notFound;
        }

        var view = new DraftView(types, draft.Entries, reader);
        List<DraftEntry> shown = [];
        foreach (var entry in draft.Entries)
        {
            if (types.Find(entry.Ref.Type) is { } type && await MayViewAsync(type, entry.Ref, view, reader, ct).ConfigureAwait(false))
            {
                shown.Add(entry);
            }
        }

        var hidden = draft.Entries.Select(e => e.Ref).Except(shown.Select(e => e.Ref)).ToHashSet();
        return new DraftReading(draft with { Entries = shown, Problems = [.. draft.Problems.Where(p => p.Object is not { } o || !hidden.Contains(o))] }, hidden.Count);
    }

    public async Task<IReadOnlyList<Draft>> ListAsync(UserId actor, bool mine, CancellationToken ct)
    {
        var drafts = await repository.ListAsync(actor, mine, ct).ConfigureAwait(false);
        return mine || !await MayApproveAsync(actor, ct).ConfigureAwait(false)
            ? drafts
            : [.. drafts.Concat(await repository.ListByStatusAsync(DraftStatus.AwaitingApproval, ct).ConfigureAwait(false)).DistinctBy(d => d.Id)];
    }

    public Task<Result<EntryResult>> SetEntryAsync(DraftId id, UserId actor, long expectedVersion, EntryRequest request, CancellationToken ct) =>
        SetEntryCoreAsync(id, actor, expectedVersion, request, quick: false, ct);

    /// <summary>Sets an entry; one of a quick edit passes the lock of somebody else when it changes only what the type leaves free (CFG §9).</summary>
    public async Task<Result<EntryResult>> SetEntryCoreAsync(DraftId id, UserId actor, long expectedVersion, EntryRequest request, bool quick, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!(await OpenAsync(id, actor, expectedVersion, ct).ConfigureAwait(false)).TryGetValue(out var draft, out var error))
        {
            return error;
        }

        if (types.Find(request.Ref.Type) is not { } type)
        {
            return Error.Create(ErrorKind.Validation, ConfigurationErrors.EntryInvalid, ("reason", "unknown_type"), ("type", request.Ref.Type));
        }

        if (await MayEditAsync(actor, AsEntry(request), new DraftView(types, [.. draft.Entries.Where(e => e.Ref != request.Ref), AsEntry(request)], actor), ct).ConfigureAwait(false) is { } forbidden)
        {
            return forbidden;
        }

        if (await LockedByOtherAsync(type, request.Ref, actor, ct).ConfigureAwait(false) is { } lockError
            && !(quick && await ChangesOnlyLockFreeAsync(type, request, ct).ConfigureAwait(false)))
        {
            return lockError;
        }

        var existing = draft.Entries.FirstOrDefault(e => e.Ref == request.Ref);
        if (existing is null && draft.Entries.Count >= settings.MaxDraftEntries)
        {
            return ConfigurationErrors.TooLarge(settings.MaxDraftEntries);
        }

        // Secrets of the new content go to the vault first; they are taken back when the change does not go through.
        var entryId = existing?.EntryId ?? Guid.CreateVersion7();
        JsonElement? content = request.Operation == EntryOperation.Delete ? null : types.Respell(request.Ref.Type, request.Content);
        IReadOnlyList<DraftSecretRef> created = [];
        if (content is { ValueKind: JsonValueKind.Object } raw)
        {
            if (!(await secrets.StoreAsync(id, entryId, raw, ct).ConfigureAwait(false)).TryGetValue(out var stored, out var secretError))
            {
                return secretError;
            }

            (content, created) = (stored.Content, stored.Created);
        }

        var (entries, entry) = Merge(draft.Entries, existing, entryId, request, content);
        var result = await CommitAsync(draft, actor, entries, entry, request.Ref, created, ct).ConfigureAwait(false);
        if (result.IsSuccess)
        {
            return result;
        }

        await secrets.DeleteAsync(id, created, ct).ConfigureAwait(false);
        return result;
    }

    public async Task<Result<Draft>> RemoveEntryAsync(DraftId id, UserId actor, long expectedVersion, Guid entryId, CancellationToken ct)
    {
        if (!(await OpenAsync(id, actor, expectedVersion, ct).ConfigureAwait(false)).TryGetValue(out var draft, out var error))
        {
            return error;
        }

        var existing = draft.Entries.FirstOrDefault(e => e.EntryId == entryId);
        if (existing is null)
        {
            return Error.Create(ErrorKind.NotFound, ConfigurationErrors.EntryInvalid, ("reason", "entry_not_found"), ("entryId", entryId));
        }

        var type = types.Find(existing.Ref.Type);
        if (type is not null && await MayEditAsync(actor, existing, new DraftView(types, draft.Entries, actor), ct).ConfigureAwait(false) is { } forbidden)
        {
            return forbidden;
        }

        List<DraftEntry> entries = [.. draft.Entries.Where(e => e.EntryId != entryId)];
        return (await CommitAsync(draft, actor, entries, null, existing.Ref, [], ct).ConfigureAwait(false)).TryGetValue(out var committed, out var failure)
            ? committed.Draft
            : failure;
    }

    public async Task<Result<Draft>> AddCollaboratorAsync(DraftId id, UserId actor, long expectedVersion, UserId collaborator, CancellationToken ct)
    {
        if (!(await OpenAsync(id, actor, expectedVersion, ct).ConfigureAwait(false)).TryGetValue(out var draft, out var error))
        {
            return error;
        }

        if (draft.Owner != actor)
        {
            return ConfigurationErrors.Forbidden("owner");
        }

        // Same permissions required: the collaborator must be allowed to edit everything the draft touches.
        if (await MayEditAllAsync(draft, collaborator, ct).ConfigureAwait(false) is { } forbidden)
        {
            return forbidden;
        }

        if (draft.Collaborators.Contains(collaborator) || collaborator == draft.Owner)
        {
            return draft;
        }

        var next = draft with { Collaborators = [.. draft.Collaborators, collaborator], UpdatedAt = time.GetUtcNow(), Version = draft.Version + 1 };
        return await repository.TryReplaceAsync(next, expectedVersion, null, ct).ConfigureAwait(false) ? next : await ConflictAsync(id, expectedVersion, ct).ConfigureAwait(false);
    }

    public async Task<Result> DiscardAsync(DraftId id, UserId actor, CancellationToken ct)
    {
        if (!(await VisibleAsync(id, actor, ct).ConfigureAwait(false)).TryGetValue(out var draft, out var error))
        {
            return error;
        }

        if (draft.Owner != actor)
        {
            return ConfigurationErrors.Forbidden("owner");
        }

        if (draft.Status != DraftStatus.Open)
        {
            return ConfigurationErrors.NotOpen(id.Value, draft.Status.ToString());
        }

        var next = draft with { Status = DraftStatus.Discarded, UpdatedAt = time.GetUtcNow(), Version = draft.Version + 1 };
        if (!await repository.TryReplaceAsync(next, draft.Version, null, ct).ConfigureAwait(false))
        {
            return (await ConflictAsync(id, draft.Version, ct).ConfigureAwait(false)).Error;
        }

        await secrets.DeleteAsync(id, await repository.GetSecretsAsync(id, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        return Result.Success();
    }

    public async Task<Result<DraftObjectState>> GetObjectAsync(DraftId id, UserId actor, ConfigObjectRef reference, CancellationToken ct)
    {
        if (!(await VisibleAsync(id, actor, ct).ConfigureAwait(false)).TryGetValue(out var draft, out var error))
        {
            return error;
        }

        if (types.Find(reference.Type) is not { } type)
        {
            return Error.Create(ErrorKind.Validation, ConfigurationErrors.EntryInvalid, ("reason", "unknown_type"), ("type", reference.Type));
        }

        var view = new DraftView(types, draft.Entries, actor);
        return await MayViewAsync(type, reference, view, actor, ct).ConfigureAwait(false)
            ? await view.GetAsync(reference, ct).ConfigureAwait(false)
            : ConfigurationErrors.Forbidden(type.PermissionFor(ConfigAccess.View).Value);
    }

    public async Task<Result<Draft>> ValidateAsync(DraftId id, UserId actor, CancellationToken ct)
    {
        if (!(await VisibleAsync(id, actor, ct).ConfigureAwait(false)).TryGetValue(out var draft, out var error))
        {
            return error;
        }

        var problems = await ValidateAllAsync(draft.Entries, actor, null, ct, draft).ConfigureAwait(false);
        return await repository.TrySetProblemsAsync(id, draft.Version, problems, ct).ConfigureAwait(false)
            ? draft with { Problems = problems }
            : await ConflictAsync(id, draft.Version, ct).ConfigureAwait(false);
    }

    public IValidationJob StartValidation(DraftId id, UserId actor, CancellationToken ct) => new ValidationJob(this, id, actor, ct);

    public Task<Result<ChangeSet>> BuildChangeSetAsync(DraftId id, UserId actor, CancellationToken ct) => BuildChangeSetAsync(id, actor, actor, ct);

    /// <summary>Whether publishing these entries needs a step-up proof of who publishes (spec CFG §7.1).</summary>
    public async Task<bool> RequiresStepUpAsync(IReadOnlyList<DraftEntry> entries, UserId actor, CancellationToken ct)
    {
        var view = new DraftView(types, entries, actor);
        foreach (var entry in entries)
        {
            if (types.Find(entry.Ref.Type) is { } type && await type.RequiresStepUpAsync(entry, view, ct).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Builds the change set of a draft <paramref name="reader"/> may see, validated for <paramref name="actor"/>, who publishes it. <paramref name="from"/> is
    /// what the draft is until the publish takes it: open, scheduled, or waiting for the approval it has just got.
    /// </summary>
    public async Task<Result<ChangeSet>> BuildChangeSetAsync(DraftId id, UserId reader, UserId actor, CancellationToken ct, DraftStatus from = DraftStatus.Open)
    {
        if (!(await VisibleAsync(id, reader, ct).ConfigureAwait(false)).TryGetValue(out var draft, out var error))
        {
            return error;
        }

        if (draft.Status != from)
        {
            return ConfigurationErrors.NotOpen(id.Value, draft.Status.ToString());
        }

        var problems = await ValidateAllAsync(draft.Entries, actor, null, ct, draft).ConfigureAwait(false);
        if (problems.Any(p => p.Severity == ProblemSeverity.Error) && await CatchUpAsync(ct).ConfigureAwait(false))
        {
            problems = await ValidateAllAsync(draft.Entries, actor, null, ct, draft).ConfigureAwait(false);
        }

        await repository.TrySetProblemsAsync(id, draft.Version, problems, ct).ConfigureAwait(false);
        var errors = problems.Count(p => p.Severity == ProblemSeverity.Error);
        if (errors > 0)
        {
            return Publish.PublishRefusal.Of(id, problems);
        }

        // Creates and updates in catalogue order, deletes after them in reverse order: referrers go before what they refer to.
        var order = types.All.Select((t, i) => (t.Type, i)).ToDictionary(x => x.Type, x => x.i, StringComparer.Ordinal);
        int Rank(DraftEntry e) => order.GetValueOrDefault(e.Ref.Type, int.MaxValue);
        var upserts = draft.Entries.Where(e => e.Operation != EntryOperation.Delete).OrderBy(Rank).ThenBy(e => e.Ref.Id);
        var deletes = draft.Entries.Where(e => e.Operation == EntryOperation.Delete).OrderByDescending(Rank).ThenBy(e => e.Ref.Id);
        return new ChangeSet(ChangeSetId.New(), id, draft.Version, [.. upserts, .. deletes]) { Scheduled = from == DraftStatus.Scheduled };
    }

    /// <summary>What is wrong here may be right by what another node wrote a moment ago: this node reads it before it refuses (spec CFG §7.1).</summary>
    /// <returns>Whether there is reason to look again.</returns>
    private async Task<bool> CatchUpAsync(CancellationToken ct)
    {
        if (revisions is not { HasOtherNodes: true })
        {
            return false;
        }

        try
        {
            (await revisions.CatchUpAsync([], ct).ConfigureAwait(false)).Dispose();
            return true;
        }
#pragma warning disable CA1031 // The problems of what this node knows stand; health says that it is behind.
        catch (Exception) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
        {
            return false;
        }
    }

    /// <summary>
    /// Adds many entries in one change (imports, CFG §10): the same rules as <see cref="SetEntryAsync"/> for each request, one write of
    /// the draft. Drafts up to <c>ValidationChunkSize</c> entries are validated when <paramref name="validate"/>; larger ones keep the
    /// problems of the entries not touched and are validated by a job (<see cref="StartValidation"/>).
    /// </summary>
    public async Task<Result<Draft>> AddEntriesAsync(DraftId id, UserId actor, long expectedVersion, IReadOnlyList<EntryRequest> requests, bool validate, CancellationToken ct,
        IReadOnlyCollection<Guid>? requiredFiles = null)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (!(await OpenAsync(id, actor, expectedVersion, ct).ConfigureAwait(false)).TryGetValue(out var draft, out var error))
        {
            return error;
        }

        List<DraftEntry?> slots = [.. draft.Entries];
        var index = new Dictionary<ConfigObjectRef, int>(slots.Count + requests.Count);
        for (var i = 0; i < slots.Count; i++)
        {
            index[slots[i]!.Ref] = i;
        }

        // As the draft will be with all the requests: an object may refer to a location that comes later in the list.
        var requested = new DraftView(types, [.. requests.Reverse().Select(AsEntry).Concat(draft.Entries).DistinctBy(e => e.Ref)], actor, draft);
        List<DraftSecretRef> created = [];
        var touched = new HashSet<ConfigObjectRef>();
        var now = time.GetUtcNow();
        foreach (var request in requests)
        {
            if (await CheckAsync(request, index.Count) is { } refused)
            {
                await secrets.DeleteAsync(id, created, ct).ConfigureAwait(false);
                return refused;
            }

            var existing = index.TryGetValue(request.Ref, out var position) ? slots[position] : null;
            var entryId = existing?.EntryId ?? Guid.CreateVersion7();
            JsonElement? content = request.Operation == EntryOperation.Delete ? null : types.Respell(request.Ref.Type, request.Content);
            if (content is { ValueKind: JsonValueKind.Object } raw && raw.GetRawText().Contains("\"$secret\"", StringComparison.Ordinal))
            {
                if (!(await secrets.StoreAsync(id, entryId, raw, ct).ConfigureAwait(false)).TryGetValue(out var stored, out var secretError))
                {
                    await secrets.DeleteAsync(id, created, ct).ConfigureAwait(false);
                    return secretError;
                }

                content = stored.Content;
                created.AddRange(stored.Created);
            }

            // A create cancelled by a delete leaves the slot of its entry empty; empty slots are dropped at the end.
            var (_, entry) = Merge(existing is null ? [] : [existing], existing, entryId, request, content);
            touched.Add(request.Ref);
            if (existing is not null)
            {
                slots[position] = entry is null ? null : entry with { UpdatedAt = now, UpdatedBy = actor };
            }
            else if (entry is not null)
            {
                index[request.Ref] = slots.Count;
                slots.Add(entry with { UpdatedAt = now, UpdatedBy = actor });
            }
        }

        List<DraftEntry> entries = [.. slots.OfType<DraftEntry>()];
        IReadOnlyList<Problem> problems = validate && entries.Count <= settings.ValidationChunkSize
            ? await ValidateAllAsync(entries, actor, null, ct, draft).ConfigureAwait(false)
            : [.. draft.Problems.Where(p => p.Object is { } o && !touched.Contains(o))];
        var oldSecrets = await repository.GetSecretsAsync(id, ct).ConfigureAwait(false);
        var keptIds = entries.Where(e => e.Content is not null).SelectMany(e => DraftSecrets.ReferencesIn(e.Content!.Value)).ToHashSet();
        var secretRefs = oldSecrets.Where(s => keptIds.Contains(s.Secret)).Concat(created).ToList();
        var next = draft with { Entries = entries, Problems = problems, UpdatedAt = now, Version = draft.Version + 1 };
        try
        {
            if (!await repository.TryReplaceAsync(next with { RequiredFiles = requiredFiles ?? [] }, draft.Version, secretRefs, ct).ConfigureAwait(false))
            {
                await secrets.DeleteAsync(id, created, ct).ConfigureAwait(false);
                return await ConflictAsync(id, draft.Version, ct).ConfigureAwait(false);
            }
        }
        catch (DraftFileGoneException gone)
        {
            await secrets.DeleteAsync(id, created, ct).ConfigureAwait(false);
            return Error.Conflict(ConfigurationErrors.ImportFileGone, ("file", gone.File.ToString("D")));
        }

        await secrets.DeleteAsync(id, oldSecrets.Where(s => !keptIds.Contains(s.Secret)), ct).ConfigureAwait(false);
        return next;

        async Task<Error?> CheckAsync(EntryRequest request, int count)
        {
            if (types.Find(request.Ref.Type) is not { } type)
            {
                return Error.Create(ErrorKind.Validation, ConfigurationErrors.EntryInvalid, ("reason", "unknown_type"), ("type", request.Ref.Type));
            }

            if (await MayEditAsync(actor, AsEntry(request), requested, ct).ConfigureAwait(false) is { } forbidden)
            {
                return forbidden;
            }

            if (await LockedByOtherAsync(type, request.Ref, actor, ct).ConfigureAwait(false) is { } lockError)
            {
                return lockError;
            }

            return !index.ContainsKey(request.Ref) && count >= settings.MaxDraftEntries ? ConfigurationErrors.TooLarge(settings.MaxDraftEntries) : null;
        }
    }

    /// <summary>Creates a draft (hidden for quick edits).</summary>
    public async Task<Result<Draft>> CreateCoreAsync(LocalizedName name, UserId owner, bool hidden, CancellationToken ct, DraftRollback? rollback = null)
    {
        var now = time.GetUtcNow();
        var draft = new Draft(DraftId.New(), name, owner, [], DraftStatus.Open, [], [], now, now, null, null, 0) { Rollback = rollback };
        await repository.AddAsync(draft, hidden, ct).ConfigureAwait(false);
        return draft;
    }

    /// <summary>Validates all entries for <paramref name="actor"/> (editor or publisher), plus what only the whole draft decides, reporting how many entries are done.</summary>
    public async Task<IReadOnlyList<Problem>> ValidateAllAsync(IReadOnlyList<DraftEntry> entries, UserId actor, Action<int>? progress, CancellationToken ct, Draft? of = null)
    {
        var view = new DraftView(types, entries, actor, of);
        List<Problem> problems = [];
        var done = 0;
        foreach (var chunk in entries.Chunk(Math.Max(1, settings.ValidationChunkSize)))
        {
            problems.AddRange(await validator.ValidateAsync(view, chunk, ct).ConfigureAwait(false));
            done += chunk.Length;
            progress?.Invoke(done);
        }

        problems.AddRange(await validator.ValidateWholeAsync(view, ct).ConfigureAwait(false));

        // Stored when a draft could hold more: it is told, and stays open until it is small enough to be published.
        if (TooMany(entries.Count) is { } tooLarge)
        {
            problems.Add(new Problem(ProblemSeverity.Error, tooLarge.Code.Value, tooLarge.Args, null, null, []));
        }
        return DraftValidator.Sort(problems);
    }

    /// <summary>Stores the problems of a validation that ran in the background; they are dropped when the draft changed meanwhile.</summary>
    public async Task<Result<Draft>> StoreProblemsAsync(Draft draft, IReadOnlyList<Problem> problems, CancellationToken ct) =>
        await repository.TrySetProblemsAsync(draft.Id, draft.Version, problems, ct).ConfigureAwait(false)
            ? draft with { Problems = problems }
            : await ConflictAsync(draft.Id, draft.Version, ct).ConfigureAwait(false);

    /// <summary>Marks a draft as waiting for approval (quick edit of a type that needs it).</summary>
    public async Task<Result<Draft>> RequestApprovalAsync(Draft draft, UserId actor, string? comment, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var next = draft with { Status = DraftStatus.AwaitingApproval, Approval = new ApprovalInfo(actor, now) { Comment = comment }, UpdatedAt = now, Version = draft.Version + 1 };
        return await repository.TryReplaceAsync(next, draft.Version, null, ct).ConfigureAwait(false) ? next : await ConflictAsync(draft.Id, draft.Version, ct).ConfigureAwait(false);
    }

    private static (List<DraftEntry> Entries, DraftEntry? Entry) Merge(IReadOnlyList<DraftEntry> current, DraftEntry? existing, Guid entryId, EntryRequest request, JsonElement? content)
    {
        List<DraftEntry> entries = [.. current.Where(e => e.EntryId != entryId)];
        var operation = request.Operation;
        long? baseVersion = request.BaseVersion;
        if (existing is not null)
        {
            // A replaced entry keeps its base version. A create that is deleted again cancels out; a delete followed by a create is an update.
            baseVersion = existing.BaseVersion;
            if (existing.Operation == EntryOperation.Create && operation == EntryOperation.Delete)
            {
                return (entries, null);
            }

            if (existing.Operation == EntryOperation.Delete && operation == EntryOperation.Create)
            {
                operation = EntryOperation.Update;
            }
            else if (existing.Operation == EntryOperation.Create && operation == EntryOperation.Update)
            {
                operation = EntryOperation.Create;
            }
        }

        var entry = new DraftEntry(entryId, request.Ref, operation, operation == EntryOperation.Create ? null : baseVersion, content, default);
        entries.Add(entry);
        return (entries, entry);
    }

    /// <summary>
    /// Replaces an entry's content and base version (a rebase on the live document, CFG §8); the entry is checked again.
    /// <paramref name="content"/> is the merged document (no new secret: secrets keep their vault references).
    /// </summary>
    public async Task<Result<EntryResult>> RebaseAsync(DraftId id, UserId actor, long expectedVersion, Guid entryId, JsonElement? content, long baseVersion,
        CancellationToken ct)
    {
        if (!(await OpenAsync(id, actor, expectedVersion, ct).ConfigureAwait(false)).TryGetValue(out var draft, out var error))
        {
            return error;
        }

        if (draft.Entries.FirstOrDefault(e => e.EntryId == entryId) is not { } existing)
        {
            return Error.Create(ErrorKind.NotFound, ConfigurationErrors.EntryInvalid, ("reason", "not_found"), ("entryId", entryId));
        }

        var entry = existing with { Content = existing.Operation == EntryOperation.Delete ? null : content, BaseVersion = baseVersion };
        List<DraftEntry> entries = [.. draft.Entries.Select(e => e.EntryId == entryId ? entry : e)];
        if (await MayEditAsync(actor, entry, new DraftView(types, entries, actor), ct).ConfigureAwait(false) is { } forbidden)
        {
            return forbidden;
        }

        if (await LockedByOtherAsync(types.Find(existing.Ref.Type)!, existing.Ref, actor, ct).ConfigureAwait(false) is { } lockError)
        {
            return lockError;
        }

        return await CommitAsync(draft, actor, entries, entry, entry.Ref, [], ct).ConfigureAwait(false);
    }

    /// <summary>Replaces a draft as the publish path changes its status (compare and swap on the version).</summary>
    public async Task<Result<Draft>> SetStatusAsync(Draft draft, DraftStatus status, DateTimeOffset? publishAt, ApprovalInfo? approval, IReadOnlyList<Problem>? problems,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var next = draft with
        {
            Status = status,
            PublishAt = publishAt,
            Approval = approval,
            Problems = problems ?? draft.Problems,
            UpdatedAt = time.GetUtcNow(),
            Version = draft.Version + 1,
        };
        return await repository.TryReplaceAsync(next, draft.Version, null, ct).ConfigureAwait(false) ? next : await ConflictAsync(draft.Id, draft.Version, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A draft whose publish wrote nothing is open again (spec CFG §7.1): with every change, with <paramref name="problems"/>, and without its approval. The
    /// hidden draft of a quick edit, which nobody would find open, waits for its approval again when it had one, and is discarded otherwise: its author
    /// got an error and has the change in the editor still.
    /// </summary>
    /// <returns>The draft as it is now, or <see langword="null"/> when somebody else changed it.</returns>
    public async Task<Draft?> ReopenUnpublishedAsync(Draft unpublished, IReadOnlyList<Problem> problems, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(unpublished);
        var next = !await repository.IsHiddenAsync(unpublished.Id, ct).ConfigureAwait(false)
            ? unpublished with { Status = DraftStatus.Open, Approval = null }
            : unpublished.Approval is { ApprovedBy: not null } approved
                ? unpublished with { Status = DraftStatus.AwaitingApproval, Approval = approved with { ApprovedBy = null, ApprovedAt = null } }
                : unpublished with { Status = DraftStatus.Discarded, Approval = null };
        next = next with { Problems = problems, UpdatedAt = time.GetUtcNow(), Version = unpublished.Version + 1 };
        if (!await repository.TryReplaceAsync(next, unpublished.Version, null, ct).ConfigureAwait(false))
        {
            return null;
        }

        if (next.Status == DraftStatus.Discarded)
        {
            await DeleteSecretsAsync(next.Id, ct).ConfigureAwait(false);
        }

        return next;
    }

    /// <summary>
    /// The problems of a draft that is open again because of <paramref name="reason"/>: a warning, because nothing in it is wrong, so it does not keep anybody
    /// from publishing it again. It takes the place of the reason of the time before.
    /// </summary>
    public static IReadOnlyList<Problem> NotPublished(IReadOnlyList<Problem> problems, Error reason) =>
    [
        .. problems.Where(p => p.Object is not null || p.Severity == ProblemSeverity.Error),
        new(ProblemSeverity.Warning, reason.Code.Value, reason.Args.Where(a => a.Key != "draftId").ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal), null, null, []),
    ];

    /// <summary>Deletes the vault secrets of a published draft (spec CFG §6.3): the modules have taken their values.</summary>
    public async Task DeleteSecretsAsync(DraftId id, CancellationToken ct) =>
        await secrets.DeleteAsync(id, await repository.GetSecretsAsync(id, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    /// <summary>A draft the actor may see (owner or collaborator), without the open check.</summary>
    public Task<Result<Draft>> FindVisibleAsync(DraftId id, UserId actor, CancellationToken ct) => VisibleAsync(id, actor, ct);

    private async Task<Result<EntryResult>> CommitAsync(
        Draft draft, UserId actor, List<DraftEntry> entries, DraftEntry? entry, ConfigObjectRef changed, IReadOnlyList<DraftSecretRef> created, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (entry is not null)
        {
            entry = entry with { UpdatedAt = now, UpdatedBy = actor };
            entries[entries.FindIndex(e => e.EntryId == entry.EntryId)] = entry;
        }

        // The changed entry and the entries that refer to it are checked again; the problems of the others stay.
        var view = new DraftView(types, entries, actor, draft);
        HashSet<ConfigObjectRef> recheck = [changed];

        // What a delete entry is blocked by depends on every other entry, so deletes are always checked again.
        recheck.UnionWith(entries.Where(e => e.Operation == EntryOperation.Delete).Select(e => e.Ref));
        foreach (var other in entries)
        {
            if (other.Content is { } content && types.Find(other.Ref.Type) is { } otherType
                && (otherType.GetReferences(content).Contains(changed) || otherType.GetSoftReferences(content).Contains(changed)))
            {
                recheck.Add(other.Ref);
            }
        }

        var fresh = await validator.ValidateAsync(view, entries.Where(e => recheck.Contains(e.Ref)), ct).ConfigureAwait(false);
        var whole = await validator.ValidateWholeAsync(view, ct).ConfigureAwait(false);
        var present = entries.Select(e => e.Ref).ToHashSet();
        var kept = draft.Problems.Where(p => p.Object is { } o && present.Contains(o) && !recheck.Contains(o));
        var problems = DraftValidator.Sort([.. kept, .. fresh, .. whole]);

        // The vault references the draft holds after the change: those of the entries that stay, plus the new ones.
        var oldSecrets = await repository.GetSecretsAsync(draft.Id, ct).ConfigureAwait(false);
        var keptIds = entries.Where(e => e.Content is not null).SelectMany(e => DraftSecrets.ReferencesIn(e.Content!.Value)).ToHashSet();
        var secretRefs = oldSecrets.Where(s => keptIds.Contains(s.Secret)).Concat(created).ToList();

        var next = draft with { Entries = entries, Problems = problems, UpdatedAt = now, Version = draft.Version + 1 };
        if (!await repository.TryReplaceAsync(next, draft.Version, secretRefs, ct).ConfigureAwait(false))
        {
            return (await ConflictAsync(draft.Id, draft.Version, ct).ConfigureAwait(false)).Error;
        }

        await secrets.DeleteAsync(draft.Id, oldSecrets.Where(s => !keptIds.Contains(s.Secret)), ct).ConfigureAwait(false);
        return new EntryResult(next, entry, [.. problems.Where(p => p.Object is { } o && recheck.Contains(o))]);
    }

    /// <summary>Whether a user may edit every entry of a draft (the publisher needs it too, spec CFG §7); the first refusal, or <see langword="null"/>.</summary>
    public async Task<Error?> MayEditAllAsync(Draft draft, UserId actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var view = new DraftView(types, draft.Entries, actor);
        foreach (var entry in draft.Entries)
        {
            if (await MayEditAsync(actor, entry, view, ct).ConfigureAwait(false) is { } forbidden)
            {
                return forbidden;
            }
        }

        return null;
    }

    private ValueTask<bool> MayApproveAsync(UserId user, CancellationToken ct) => authorizer.IsAllowedAsync(user, Publish.DraftPublisher.ApprovePermission, null, ct);

    /// <summary>An object in a draft: where it is now and where the draft puts it.</summary>
    private ValueTask<bool> MayViewAsync(IConfigurableObjectType type, ConfigObjectRef reference, DraftView view, UserId reader, CancellationToken ct) =>
        view.TryGetEntry(reference, out var entry)
            ? authorizer.MayChangeAsync(reader, type.PermissionFor(ConfigAccess.View), entry!, view, ct)
            : authorizer.IsAllowedAsync(reader, type.PermissionFor(ConfigAccess.View), reference, ct);

    private static DraftEntry AsEntry(EntryRequest request) =>
        new(Guid.Empty, request.Ref, request.Operation, request.BaseVersion, request.Operation == EntryOperation.Delete ? null : request.Content, default);

    private async Task<Error?> MayEditAsync(UserId actor, DraftEntry entry, DraftView view, CancellationToken ct) =>
        types.Find(entry.Ref.Type)?.PermissionFor(ConfigAccess.Edit) is { } permission && !await authorizer.MayChangeAsync(actor, permission, entry, view, ct).ConfigureAwait(false)
            ? ConfigurationErrors.Forbidden(permission.Value)
            : null;

    /// <summary>Edits of a soft-locked type are refused while another user holds the object's lock (CFG §9).</summary>
    private async Task<Error?> LockedByOtherAsync(IConfigurableObjectType type, ConfigObjectRef obj, UserId actor, CancellationToken ct)
    {
        if (locks is null || !type.SupportsSoftLock || await locks.GetAsync(obj, ct).ConfigureAwait(false) is not { } held || held.User == actor)
        {
            return null;
        }

        return Error.Create(ErrorKind.Conflict, ConfigurationErrors.LockHeldBy, ("user", held.User.Value), ("since", held.AcquiredAt));
    }

    /// <summary>Whether an update leaves every member of the live document as it is, but those a lock does not hold.</summary>
    private static async Task<bool> ChangesOnlyLockFreeAsync(IConfigurableObjectType type, EntryRequest request, CancellationToken ct)
    {
        if (type.LockFreeMembers.Count == 0 || request is not { Operation: EntryOperation.Update, Content: { ValueKind: JsonValueKind.Object } content }
            || (await type.LoadAsync(request.Ref.Id, ct).ConfigureAwait(false))?.Content is not { ValueKind: JsonValueKind.Object } live)
        {
            return false;
        }

        var names = content.EnumerateObject().Concat(live.EnumerateObject()).Select(p => p.Name).Distinct(StringComparer.Ordinal).Except(type.LockFreeMembers, StringComparer.Ordinal);
        return names.All(n => content.TryGetProperty(n, out var after) && live.TryGetProperty(n, out var before) && JsonElement.DeepEquals(before, after));
    }

    private async Task<Result<Draft>> VisibleAsync(DraftId id, UserId actor, CancellationToken ct)
    {
        var draft = await repository.GetAsync(id, ct).ConfigureAwait(false);
        return draft is not null && (draft.Owner == actor || draft.Collaborators.Contains(actor)) && draft.Status != DraftStatus.Discarded
            ? draft
            : ConfigurationErrors.NotFound(id.Value);
    }

    private async Task<Result<Draft>> OpenAsync(DraftId id, UserId actor, long expectedVersion, CancellationToken ct)
    {
        if (!(await VisibleAsync(id, actor, ct).ConfigureAwait(false)).TryGetValue(out var draft, out var error))
        {
            return error;
        }

        if (draft.Status != DraftStatus.Open)
        {
            return ConfigurationErrors.NotOpen(id.Value, draft.Status.ToString());
        }

        return draft.Version == expectedVersion ? draft : ConfigurationErrors.VersionConflict(expectedVersion, draft.Version);
    }

    private async Task<Result<Draft>> ConflictAsync(DraftId id, long expected, CancellationToken ct)
    {
        var actual = (await repository.GetAsync(id, ct).ConfigureAwait(false))?.Version ?? -1;
        return ConfigurationErrors.VersionConflict(expected, actual);
    }
}
