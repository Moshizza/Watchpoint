using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Drafts;
using Watchpoint.Configuration.Internal.Publish;
using Watchpoint.Configuration.Internal.Validation;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Configuration.Internal.ImportExport;

/// <summary>
/// Bundle import (spec CFG §10.1): the bundle becomes the entries of a new draft; nothing is live until the draft is published.
/// Same site keeps the ids (existing objects are updated from their live version); other site gives new ids, re-maps the references
/// between bundle objects, and maps the objects of name-matched types (<see cref="IConfigurableObjectType.ImportMatchKey"/>) to the
/// target's objects with the same key. A reference to an object neither in the bundle nor in the target is reported
/// (<c>config.import.unmapped_reference</c>); an explicit <see cref="ImportRequest.Mapping"/> answers it.
/// </summary>
internal sealed class BundleImporter(DraftService drafts, IConfigObjectTypeRegistry types, IConfigurationAuthorizer authorizer, ILogger logger, IConfigAudit? audit = null)
{
    public async Task<Result<ImportReport>> ImportAsync(ConfigBundle bundle, ImportRequest request, UserId actor, CancellationToken ct, BundleFiles? files = null)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(request);
        if (Check(bundle, files is not null) is { } invalid)
        {
            return invalid;
        }

        foreach (var name in bundle.Objects.Select(o => o.Type).Distinct(StringComparer.Ordinal))
        {
            var permission = types.Find(name)!.PermissionFor(ConfigAccess.Edit);
            if (!await authorizer.IsAllowedAsync(actor, permission, null, ct).ConfigureAwait(false))
            {
                return ConfigurationErrors.Forbidden(permission.Value);
            }
        }

        if (files is not null && await files.CheckAsync(ct).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var live = new LiveCache(types);
        var (map, matched) = await MapAsync(bundle, request, live, ct).ConfigureAwait(false);
        foreach (var (id, same) in files?.Same ?? [])
        {
            map[id] = same;
        }

        var inBundle = bundle.Objects.Select(o => new ConfigObjectRef(o.Type, map[o.Id])).ToHashSet();

        List<ImportItem> items = [];
        List<EntryRequest> entries = [];
        List<Problem> unmapped = [];
        List<SecretToProvide> secrets = [];
        foreach (var obj in bundle.Objects)
        {
            var source = new ConfigObjectRef(obj.Type, obj.Id);
            var target = new ConfigObjectRef(obj.Type, map[obj.Id]);
            if (matched.Contains(obj.Id))
            {
                items.Add(new ImportItem(source, target, ImportAction.Matched, false));
                continue;
            }

            var current = await live.LoadAsync(target, ct).ConfigureAwait(false);
            var content = (JsonObject)JsonPointers.RemapIds(JsonNode.Parse(obj.Content.GetRawText()), map)!;
            foreach (var path in JsonPointers.SecretPlaceholders(obj.Content))
            {
                // An update keeps the secret the live object has there; a new object needs one.
                if (current is not null && JsonPointers.TryGet(current.Content, path, out var kept) && kept.ValueKind == JsonValueKind.Object)
                {
                    Replace(content, path, JsonNode.Parse(kept.GetRawText()));
                }
                else
                {
                    secrets.Add(new SecretToProvide(target, path));
                }
            }

            var document = types.Find(obj.Type)!.Respell(NodeJson.ToElement(content));

            // What a document only points at is mapped like a reference, but its absence blocks nothing: the module says what is missing.
            foreach (var reference in types.Find(obj.Type)!.GetSoftReferences(document).Distinct())
            {
                if (!inBundle.Contains(reference) && await live.LoadAsync(reference, ct).ConfigureAwait(false) is null)
                {
                    unmapped.Add(new Problem(
                        ProblemSeverity.Warning, ConfigurationErrors.ImportUnmappedReference, Args.Of(("type", reference.Type), ("id", reference.Id)), target,
                        PathOf(document, reference.Id), []));
                }
            }
            foreach (var reference in types.Find(obj.Type)!.GetReferences(document).Distinct())
            {
                if (!inBundle.Contains(reference) && await live.LoadAsync(reference, ct).ConfigureAwait(false) is null)
                {
                    unmapped.Add(new Problem(
                        ProblemSeverity.Error, ConfigurationErrors.ImportUnmappedReference, Args.Of(("type", reference.Type), ("id", reference.Id)), target,
                        PathOf(document, reference.Id), []));
                }
            }

            if (current is null)
            {
                items.Add(new ImportItem(source, target, ImportAction.Create, false));
                entries.Add(new EntryRequest(target, EntryOperation.Create, null, document));
            }
            else if (files?.BringsNew(obj.Id) != true && JsonElement.DeepEquals(current.Content, document))
            {
                items.Add(new ImportItem(source, target, ImportAction.Unchanged, false));
            }
            else
            {
                var conflict = request.Mode == ImportMode.SameSite && obj.Id == target.Id && current.Version != obj.Version;
                items.Add(new ImportItem(source, target, ImportAction.Update, conflict));
                entries.Add(new EntryRequest(target, EntryOperation.Update, current.Version, document));
            }

            if (drafts.TooMany(entries.Count) is { } tooLarge)
            {
                return tooLarge;
            }
        }

        DraftId? draftId = null;
        var imported = bundle.Objects.Select(o => o.Id).Where(id => !matched.Contains(id)).ToList();
        var newFiles = files?.New(imported) ?? [];
        if (!request.DryRun)
        {
            // Before the draft, which references them with its entries: whatever stops the import leaves files nothing uses (FIL §7).
            if (newFiles.Count > 0)
            {
                if (!(await files!.StoreAsync(newFiles, ct).ConfigureAwait(false)).TryGetValue(out var stored, out var refusedFile))
                {
                    return refusedFile;
                }

                entries = [.. entries.Select(e => e with { Content = NodeJson.ToElement(JsonPointers.RemapIds(JsonNode.Parse(e.Content!.Value.GetRawText()), stored)) })];
            }

            // The draft is written only where these are still there: one this site had may go at any moment until then.
            var required = files is null ? [] : entries.SelectMany(e => types.Find(e.Ref.Type)!.GetFiles(e.Content!.Value)).Select(u => u.File).Where(files.IsHere).ToHashSet();
            var created = await drafts.CreateCoreAsync(request.DraftName ?? LocalizedName.Of("Import"), actor, hidden: false, ct).ConfigureAwait(false);
            if (!created.TryGetValue(out var draft, out var createError))
            {
                return createError;
            }

            if (!(await drafts.AddEntriesAsync(draft.Id, actor, draft.Version, entries, validate: true, ct, required).ConfigureAwait(false)).TryGetValue(out _, out var addError))
            {
                await drafts.DiscardAsync(draft.Id, actor, ct).ConfigureAwait(false);
                return addError;
            }

            draftId = draft.Id;
            int creates = Count(ImportAction.Create), updates = Count(ImportAction.Update);
            ConfigurationLog.Imported(logger, draft.Id.Value, actor.Value, creates, updates);
            await audit.RecordAsync(logger, "config.imported", draft.Id.Value, a => a.ImportedAsync(draft.Id, actor, "bundle", [.. entries.Select(e => e.Ref)],
                files is null ? null : new ImportedFiles(newFiles.Count, files.Reused(imported)), CancellationToken.None))
                .ConfigureAwait(false);
        }

        return new ImportReport(
            Count(ImportAction.Create), Count(ImportAction.Update), Count(ImportAction.Unchanged), Count(ImportAction.Matched), items.Count(i => i.Conflict),
            items, DraftValidator.Sort(unmapped), secrets, draftId, newFiles.Count);

        int Count(ImportAction action) => items.Count(i => i.Action == action);
    }

    private Error? Check(ConfigBundle bundle, bool withFiles)
    {
        if (bundle.Files.Count > 0 && !withFiles)
        {
            return Error.Create(ErrorKind.Validation, ConfigurationErrors.ImportInvalidBundle, ("reason", "files"));
        }

        var seen = new HashSet<Guid>();
        for (var i = 0; i < bundle.Objects.Count; i++)
        {
            var obj = bundle.Objects[i];
            if (types.Find(obj.Type) is null)
            {
                return Error.Create(ErrorKind.Validation, ConfigurationErrors.ImportInvalidBundle, ("reason", "unknown_type"), ("index", i), ("type", obj.Type));
            }

            if (obj.Content.ValueKind != JsonValueKind.Object)
            {
                return Error.Create(ErrorKind.Validation, ConfigurationErrors.ImportInvalidBundle, ("reason", "object"), ("index", i));
            }

            if (!seen.Add(obj.Id))
            {
                return Error.Create(ErrorKind.Validation, ConfigurationErrors.ImportInvalidBundle, ("reason", "duplicate"), ("index", i), ("id", obj.Id));
            }
        }

        return null;
    }

    /// <summary>The target id of every bundle object (and of the explicit mapping), and the bundle objects matched to existing ones by key.</summary>
    private async Task<(Dictionary<Guid, Guid> Map, HashSet<Guid> Matched)> MapAsync(ConfigBundle bundle, ImportRequest request, LiveCache live, CancellationToken ct)
    {
        var map = new Dictionary<Guid, Guid>(request.Mapping ?? new Dictionary<Guid, Guid>());
        var matched = new HashSet<Guid>();
        foreach (var obj in bundle.Objects)
        {
            if (map.ContainsKey(obj.Id))
            {
                continue;
            }

            if (request.Mode == ImportMode.SameSite)
            {
                map[obj.Id] = obj.Id;
                continue;
            }

            var type = types.Find(obj.Type)!;
            if (type.ImportMatchKey is { } key && JsonPointers.TryGet(obj.Content, key, out var value) && value.ValueKind == JsonValueKind.String
                && (await live.ByKeyAsync(type, key, ct).ConfigureAwait(false)).TryGetValue(value.GetString()!, out var existing))
            {
                map[obj.Id] = existing;
                matched.Add(obj.Id);
                continue;
            }

            map[obj.Id] = Guid.CreateVersion7();
        }

        return (map, matched);
    }

    private static void Replace(JsonObject root, string path, JsonNode? value)
    {
        var tokens = JsonPointers.Tokens(path);
        JsonNode? parent = root;
        foreach (var token in tokens.Take(tokens.Count - 1))
        {
            parent = parent is JsonArray array ? array[int.Parse(token, System.Globalization.CultureInfo.InvariantCulture)] : parent?[token];
        }

        switch (parent)
        {
            case JsonArray array:
                array[int.Parse(tokens[^1], System.Globalization.CultureInfo.InvariantCulture)] = value;
                break;
            case JsonObject obj:
                obj[tokens[^1]] = value;
                break;
        }
    }

    private static string? PathOf(JsonElement document, Guid id)
    {
        string? found = null;
        var text = id.ToString("D");
        JsonPointers.EachString(document, string.Empty, (path, value) => found ??= string.Equals(value, text, StringComparison.OrdinalIgnoreCase) ? path : null);
        return found;
    }

    /// <summary>Live documents read once per import.</summary>
    private sealed class LiveCache(IConfigObjectTypeRegistry types)
    {
        private readonly Dictionary<ConfigObjectRef, ConfigDocument?> _documents = [];
        private readonly Dictionary<string, Dictionary<string, Guid>> _keys = new(StringComparer.Ordinal);

        public async ValueTask<ConfigDocument?> LoadAsync(ConfigObjectRef reference, CancellationToken ct)
        {
            if (!_documents.TryGetValue(reference, out var document))
            {
                document = types.Find(reference.Type) is { } type ? await type.LoadAsync(reference.Id, ct).ConfigureAwait(false) : null;
                _documents[reference] = document;
            }

            return document;
        }

        public async ValueTask<Dictionary<string, Guid>> ByKeyAsync(IConfigurableObjectType type, string key, CancellationToken ct)
        {
            if (!_keys.TryGetValue(type.Type, out var index))
            {
                index = new Dictionary<string, Guid>(StringComparer.Ordinal);
                await foreach (var document in type.ListAsync(new ConfigListQuery(), ct).ConfigureAwait(false))
                {
                    if (JsonPointers.TryGet(document.Content, key, out var value) && value.ValueKind == JsonValueKind.String)
                    {
                        index.TryAdd(value.GetString()!, document.Ref.Id);
                    }
                }

                _keys[type.Type] = index;
            }

            return index;
        }
    }
}
