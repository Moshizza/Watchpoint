using System.Data.Common;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Synoptics.Internal.Backgrounds;
using Watchpoint.Synoptics.Internal.Live;
using Watchpoint.Synoptics.Internal.Storage;

namespace Watchpoint.Synoptics.Internal;

/// <summary>
/// Publishing plans (spec SYN §5): the documents, written at the current version, and their file references in the publish
/// transaction. A published document is referenced twice: by the document, which is what it shows now, and by the publish,
/// which is never removed, so that a rollback finds every file of the version it returns to (FIL §7).
/// </summary>
internal sealed class SynopticConfigApplier(ISynopticStore store, DocumentMigrator migrator, IFileStore files, IFileReferences references, ThumbnailBuilder thumbnails,
    PlanChanges changes) : IConfigApplier
{
    public const string OwnerModule = "synoptics";

    public const string DocumentEntity = "document";

    public const string PublishEntity = "publish";

    public string Module => SynopticTypes.Module;

    public async Task<Result<IReadOnlyList<AppliedEntry>>> PrepareApplyAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection, DbTransaction transaction,
        ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(context);
        List<StoredDocument> upserts = [];
        List<(string, Guid)> deletes = [];
        List<AppliedEntry> applied = [];
        List<FileRef> kept = [];
        Dictionary<Guid, IReadOnlyList<FileRef>> current = [];
        foreach (var entry in entries)
        {
            var stored = await store.LoadAsync(entry.Ref.Type, entry.Ref.Id, ct).ConfigureAwait(false);
            var before = stored is null ? (System.Text.Json.JsonElement?)null : SynopticDocuments.Parse(stored.Content);
            var document = entry.Ref.Type == SynopticTypes.Document;
            if (entry.Operation == EntryOperation.Delete)
            {
                deletes.Add((entry.Ref.Type, entry.Ref.Id));
                applied.Add(new AppliedEntry(entry.Ref, entry.Operation, 0, before, null));
                if (document)
                {
                    current[entry.Ref.Id] = [];
                }

                continue;
            }

            var content = entry.Content!.Value;
            if (document)
            {
                if (!migrator.Migrate(content).TryGetValue(out content, out var unsupported))
                {
                    return unsupported;
                }

                List<FileRef> uses = [];
                foreach (var use in SynopticObjectType.FilesOf(content))
                {
                    // A missing file was accepted as a warning: there is nothing to keep.
                    if ((await files.GetInfoAsync(FileId.From(use.File), ct).ConfigureAwait(false)).TryGetValue(out var info, out _) && info.Category.Code == use.Category)
                    {
                        uses.Add(new FileRef(info.Id, OwnerModule, DocumentEntity, entry.Ref.Id, use.Role));
                    }
                }

                current[entry.Ref.Id] = uses;
                kept.AddRange(uses.Select(u => u with { EntityType = PublishEntity, EntityId = context.ChangeSet.Value }));
            }

            // The version of the publish: it only grows, also for a plan that was deleted and comes back.
            var thumbnail = document && Bindings.Object(content, "canvas") is { } canvas && Bindings.Object(canvas, "background") is { } background
                && Guid.TryParse(Bindings.Text(background, "file"), out var drawing)
                    ? await thumbnails.OfAsync(drawing, Bindings.Text(background, "kind"), ct).ConfigureAwait(false)
                    : null;
            var summary = document ? (PlanSummary.Of(content) with { Thumbnail = thumbnail is not null }).Write() : null;
            upserts.Add(new StoredDocument(entry.Ref.Type, entry.Ref.Id, context.Version, content.GetRawText(), summary) { Thumbnail = thumbnail });
            applied.Add(new AppliedEntry(entry.Ref, entry.Operation, context.Version, before, content));
        }

        await store.WriteAsync(upserts, deletes, connection, transaction, ct).ConfigureAwait(false);
        foreach (var (id, uses) in current)
        {
            var replaced = await references.ReplaceForEntityAsync(OwnerModule, DocumentEntity, id, uses, connection, transaction, ct).ConfigureAwait(false);
            if (!replaced.IsSuccess)
            {
                return replaced.Error;
            }
        }

        if (kept.Count > 0)
        {
            var added = await references.ReplaceForEntityAsync(OwnerModule, PublishEntity, context.ChangeSet.Value, [.. kept.Distinct()], connection, transaction, ct)
                .ConfigureAwait(false);
            if (!added.IsSuccess)
            {
                return added.Error;
            }
        }

        return applied;
    }

    // Nothing is kept in memory: the open viewers of this node are told. Those of the others are told by the revision (STO §7.4).
    public ValueTask CompleteApplyAsync(IReadOnlyList<AppliedEntry> applied, ConfigApplyContext context, CancellationToken ct)
    {
        changes.Published();
        return ValueTask.CompletedTask;
    }

    public ValueTask ReloadAsync(IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct)
    {
        changes.Published();
        return ValueTask.CompletedTask;
    }
}
