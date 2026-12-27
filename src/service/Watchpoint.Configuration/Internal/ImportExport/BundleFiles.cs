using System.Security.Cryptography;
using Watchpoint.Api.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Configuration.Internal.ImportExport;

/// <summary>
/// The files of a bundle on their way into this site (spec CFG §10.1). The modules say which files their documents use. A file the site has
/// already, among those the user may read, is used again; the others are stored with the checks of an upload. Files nothing references in the
/// end are collected by the file store.
/// </summary>
internal sealed class BundleFiles(BundlePackage package, ICurrentUser user, IFileStore store, IFileTransfer transfer, IConfigObjectTypeRegistry types, bool dryRun)
{
    private const int MaxNameLength = 200;

    private readonly Dictionary<Guid, BundleFile> _listed = package.Bundle.Files.ToDictionary(f => f.Id);

    /// <summary>The files each object uses, but those that were gone when the bundle was exported.</summary>
    private readonly Dictionary<Guid, List<Guid>> _uses = [];

    /// <summary>The first document that uses a file: the one a refusal names.</summary>
    private readonly Dictionary<Guid, BundleObject> _usedBy = [];

    /// <summary>The files of the bundle that this site has already, with their ids here.</summary>
    public Dictionary<Guid, Guid> Same { get; } = [];

    /// <summary>The name of a document of a bundle, for a message.</summary>
    public static string NameOf(BundleObject document, string language)
    {
        var name = DocumentName.Of(document.Content)?.Resolve(language) ?? $"{document.Type} {document.Id:D}";
        return name.Length <= MaxNameLength ? name : name[..MaxNameLength];
    }

    /// <summary>
    /// Checks that every document has its files, that the user may store them, and which ones this site has. For a dry run the others are
    /// checked as if they were stored.
    /// </summary>
    public async Task<Error?> CheckAsync(CancellationToken ct)
    {
        if (Collect() is { } missing)
        {
            return missing;
        }

        foreach (var (id, document) in _usedBy.DistinctBy(u => _listed[u.Key].Category))
        {
            if (!await transfer.CanImportAsync(_listed[id].Category, user, ct).ConfigureAwait(false))
            {
                return ConfigurationErrors.Forbidden(types.Find(document.Type)!.PermissionFor(ConfigAccess.Edit).Value);
            }
        }

        foreach (var file in _usedBy.Keys.Select(id => _listed[id]))
        {
            if (await transfer.FindSameAsync(file.Category, file.Sha256, FileId.From(file.Id), user, ct).ConfigureAwait(false) is { } same)
            {
                // What the bundle holds is checked all the same: a damaged one is not taken for whole.
                if (!await IsAsListedAsync(file, ct).ConfigureAwait(false))
                {
                    return Refused(file, ConfigurationErrors.ImportFileChanged);
                }

                if (dryRun || (await transfer.HoldAsync(same.Id, ct).ConfigureAwait(false)).IsSuccess)
                {
                    Same[file.Id] = same.Id.Value;
                    continue;
                }
            }

            if (dryRun && await ReadAsync(file, async (f, content) => (await transfer.CheckAsync(f, content, ct).ConfigureAwait(false)) is { IsSuccess: false } refusal ? refusal.Error : null, ct)
                .ConfigureAwait(false) is { } refused)
            {
                return refused;
            }
        }

        return null;
    }

    /// <summary>Whether an object uses a file this site does not have: then it changes, even where its document reads the same.</summary>
    public bool BringsNew(Guid obj) => _uses.GetValueOrDefault(obj, []).Any(id => !Same.ContainsKey(id));

    /// <summary>The files to store for these objects, each content once.</summary>
    public IReadOnlyList<BundleFile> New(IEnumerable<Guid> objects) =>
        [.. objects.SelectMany(o => _uses.GetValueOrDefault(o, [])).Where(id => !Same.ContainsKey(id)).Distinct().Select(id => _listed[id]).DistinctBy(f => (f.Category, f.Sha256))];

    /// <summary>Stores files of <see cref="New"/>; the ids of the bundle with the new ones, also of files with the same content.</summary>
    public async Task<Result<Dictionary<Guid, Guid>>> StoreAsync(IReadOnlyList<BundleFile> files, CancellationToken ct)
    {
        Dictionary<Guid, Guid> stored = [];
        foreach (var file in files)
        {
            var refused = await ReadAsync(file, async (f, content) =>
            {
                if (!(await store.PutAsync(f, content, ct).ConfigureAwait(false)).TryGetValue(out var info, out var refusal))
                {
                    return refusal;
                }

                foreach (var alike in _listed.Values.Where(l => !l.Missing && l.Category == file.Category && l.Sha256 == file.Sha256))
                {
                    stored[alike.Id] = info.Id.Value;
                }

                return null;
            }, ct).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }
        }

        return stored;
    }

    private Error? Collect()
    {
        foreach (var obj in package.Bundle.Objects)
        {
            List<Guid> uses = [];
            foreach (var use in types.Find(obj.Type)!.GetFiles(obj.Content))
            {
                if (!_listed.TryGetValue(use.File, out var file))
                {
                    return Error.Unprocessable(ConfigurationErrors.ImportFileMissing, ("document", NameOf(obj, user.Language)), ("file", use.File.ToString("D")));
                }

                if (file.Missing)
                {
                    continue;
                }

                _usedBy.TryAdd(file.Id, obj);
                uses.Add(file.Id);
                if (package.SizeOf(file) != file.Size)
                {
                    return Refused(file, package.SizeOf(file) is null ? ConfigurationErrors.ImportFileMissing : ConfigurationErrors.ImportFileChanged);
                }

                if (file.Category != use.Category)
                {
                    return Refused(file, ConfigurationErrors.ImportFileRefused, "category");
                }
            }

            _uses[obj.Id] = uses;
        }

        return null;
    }

    /// <summary>Gives a file of the bundle to the file store and says what it refuses in terms of the document.</summary>
    private async Task<Error?> ReadAsync(BundleFile file, Func<NewFile, Stream, Task<Error?>> take, CancellationToken ct)
    {
        try
        {
            var content = await package.OpenAsync(file, ct).ConfigureAwait(false);
            await using (content.ConfigureAwait(false))
            {
                var error = await take(new NewFile(file.Name, file.ContentType, file.Category, user.UserId, null, ExpectedSha256: file.Sha256), content).ConfigureAwait(false);
                return error is null || error.Kind == ErrorKind.Unavailable || error.Code.Value == FileErrors.QuotaExceeded ? error
                    : error.Code.Value switch
                    {
                        FileErrors.UploadHashMismatch => Refused(file, ConfigurationErrors.ImportFileChanged),
                        FileErrors.TypeNotAllowed or FileErrors.TypeMismatch => Refused(file, ConfigurationErrors.ImportFileRefused, "type"),
                        FileErrors.SizeTooLarge => Refused(file, ConfigurationErrors.ImportFileRefused, "size"),
                        FileErrors.Infected => Refused(file, ConfigurationErrors.ImportFileRefused, "infected"),
                        FileErrors.CategoryUnknown => Refused(file, ConfigurationErrors.ImportFileRefused, "category"),
                        FileErrors.ContentInvalid => Refused(file, ConfigurationErrors.ImportFileRefused, "content"),
                        _ => Refused(file, ConfigurationErrors.ImportFileRefused, "name"),
                    };
            }
        }
        catch (InvalidDataException)
        {
            return Refused(file, ConfigurationErrors.ImportFileChanged);
        }
    }

    private async Task<bool> IsAsListedAsync(BundleFile file, CancellationToken ct)
    {
        try
        {
            var content = await package.OpenAsync(file, ct).ConfigureAwait(false);
            await using (content.ConfigureAwait(false))
            {
                return Convert.ToHexStringLower(await SHA256.HashDataAsync(content, ct).ConfigureAwait(false)) == file.Sha256;
            }
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>A name the file store does not take is not shown either.</summary>
    private Error Refused(BundleFile file, string code, string? reason = null)
    {
        var document = ("document", (object?)NameOf(_usedBy[file.Id], user.Language));
        var name = ("file", (object?)(reason == "name" ? file.Id.ToString("D") : file.Name));
        return reason is null ? Error.Unprocessable(code, document, name) : Error.Unprocessable(code, document, name, ("reason", reason));
    }
}
