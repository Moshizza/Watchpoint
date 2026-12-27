using System.Data.Common;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Configuration.Internal.Drafts;

/// <summary>
/// The file references of drafts (spec FIL §7): a draft that can still be published references the files its documents use, so
/// that an upload only a draft uses is not collected. The repositories write them with the draft itself. Without a file store,
/// nothing happens.
/// </summary>
internal sealed class DraftFiles(IConfigObjectTypeRegistry types, IFileStore? store = null, IFileReferences? references = null)
{
    public const string OwnerModule = "configuration";

    public const string EntityType = "draft";

    public async Task WriteAsync(Draft draft, DbConnection? connection, DbTransaction? transaction, CancellationToken ct)
    {
        if (store is null || references is null)
        {
            return;
        }

        List<FileRef> wanted = [];
        if (draft.Status is DraftStatus.Open or DraftStatus.AwaitingApproval or DraftStatus.Scheduled or DraftStatus.Publishing)
        {
            var uses = draft.Entries
                .Where(e => e.Content is not null && types.Find(e.Ref.Type) is not null)
                .SelectMany(e => types.Find(e.Ref.Type)!.GetFiles(e.Content!.Value))
                .Distinct();
            foreach (var use in uses)
            {
                // A file that is not there, or of another kind, is not referenced: validation names it.
                if ((await store.GetInfoAsync(FileId.From(use.File), ct).ConfigureAwait(false)).TryGetValue(out var info, out _) && info.Category.Code == use.Category)
                {
                    wanted.Add(new FileRef(info.Id, OwnerModule, EntityType, draft.Id.Value, use.Role));
                }
            }
        }

        if (draft.RequiredFiles.FirstOrDefault(id => wanted.All(w => w.File.Value != id)) is var gone && gone != Guid.Empty)
        {
            throw new DraftFileGoneException(gone);
        }

        // A file deleted between the two steps refuses the whole replacement and leaves the references as they were.
        var replaced = await references.ReplaceForEntityAsync(OwnerModule, EntityType, draft.Id.Value, wanted, connection, transaction, ct).ConfigureAwait(false);
        if (!replaced.IsSuccess && draft.RequiredFiles.Count > 0)
        {
            throw new DraftFileGoneException(draft.RequiredFiles.First());
        }
    }
}
