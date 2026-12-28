using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Synoptics.Internal.Storage;

namespace Watchpoint.Synoptics.Internal;

/// <summary>Reads the published documents, migrated to the current version (the stored ones stay as they are).</summary>
internal sealed class SynopticDocuments(ISynopticStore store, DocumentMigrator migrator, ILogger<SynopticDocuments> logger)
{
    private readonly ConcurrentDictionary<(Guid, long), bool> _logged = new();

    public async Task<ConfigDocument?> LoadAsync(string type, Guid id, CancellationToken ct) =>
        await store.LoadAsync(type, id, ct).ConfigureAwait(false) is { } stored ? Read(stored) : null;

    public async Task<IReadOnlyList<ConfigDocument>> LoadManyAsync(string type, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        [.. (await store.LoadManyAsync(type, ids, ct).ConfigureAwait(false)).Select(Read)];

    public async IAsyncEnumerable<ConfigDocument> ListAsync(string type, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var stored in store.ListAsync(type, ct).ConfigureAwait(false))
        {
            yield return Read(stored);
        }
    }

    private ConfigDocument Read(StoredDocument stored)
    {
        var content = Parse(stored.Content);
        if (stored.Type == SynopticTypes.Document && migrator.Migrate(content).TryGetValue(out var migrated, out _))
        {
            var from = DocumentMigrator.VersionOf(content);
            if (from < migrator.CurrentVersion && _logged.TryAdd((stored.Id, stored.Version), true))
            {
                SynopticsLog.MigratedOnRead(logger, stored.Id, from, migrator.CurrentVersion);
            }

            content = migrated;
        }

        return new ConfigDocument(new ConfigObjectRef(stored.Type, stored.Id), stored.Version, content);
    }

    public static JsonElement Parse(string content)
    {
        using var document = JsonDocument.Parse(content);
        return document.RootElement.Clone();
    }
}

/// <summary>The plan as a configuration object (spec SYN §5): drafts, publishing, versions, import and export are CFG's.</summary>
internal sealed class SynopticObjectType(SynopticDocuments documents, DocumentValidator validator, DocumentMigrator migrator) : IConfigurableObjectType
{
    public string Type => SynopticTypes.Document;

    public string Module => SynopticTypes.Module;

    public bool SupportsSoftLock => true;

    public bool Tabular => false;

    public JsonElement? Schema => null;

    public string? LocationProperty => "location";

    public PermissionCode PermissionFor(ConfigAccess access) => SynopticPermissions.For(access);

    public Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct) => documents.LoadAsync(Type, id, ct);

    public Task<IReadOnlyList<ConfigDocument>> LoadManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) => documents.LoadManyAsync(Type, ids, ct);

    public IAsyncEnumerable<ConfigDocument> ListAsync(ConfigListQuery query, CancellationToken ct)
    {
        var all = documents.ListAsync(Type, ct);
        return query?.Take is { } take ? all.Take(take) : all;
    }

    public ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct) =>
        entry.Operation == EntryOperation.Delete ? ValueTask.FromResult<IReadOnlyList<Problem>>([]) : validator.ValidateAsync(entry, draft, ct);

    public IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content) => [];

    public IReadOnlyList<ConfigObjectRef> GetSoftReferences(JsonElement content) =>
    [
        .. Bindings.Of(Current(content)).Where(b => b.Kind != BindingKind.File)
            .Select(b => new ConfigObjectRef(TargetType(b.Kind), b.Id)).Distinct(),
    ];

    public IReadOnlyList<ConfigFileUse> GetFiles(JsonElement content) => FilesOf(Current(content));

    public static IReadOnlyList<ConfigFileUse> FilesOf(JsonElement document) =>
    [
        .. Bindings.Of(document).Where(b => b.Kind == BindingKind.File)
            .Select(b => b.Path.StartsWith("/canvas/", StringComparison.Ordinal)
                ? new ConfigFileUse(b.Id, [SynopticTypes.BackgroundCategory(BackgroundKind(document))], "background")
                : new ConfigFileUse(b.Id, SynopticTypes.ImageCategories, "image"))
            .Distinct(),
    ];

    private static string? BackgroundKind(JsonElement document) =>
        Bindings.Object(document, "canvas") is { } canvas && Bindings.Object(canvas, "background") is { } background ? Bindings.Text(background, "kind") : null;

    private JsonElement Current(JsonElement content) => migrator.Migrate(content).TryGetValue(out var migrated, out _) ? migrated : content;

    private static string TargetType(BindingKind kind) => kind switch
    {
        BindingKind.Device => "registry.device",
        BindingKind.Location => "registry.location",
        BindingKind.Synoptic => SynopticTypes.Document,
        BindingKind.Automation => SynopticTypes.Automation,
        _ => SynopticTypes.SmartSymbol,
    };
}

/// <summary>The codes of the permission catalogue for synoptics (spec RGT §4.1).</summary>
internal static class SynopticPermissions
{
    private static readonly PermissionCode _view = PermissionCode.FromTrusted("config.synoptics.view");
    private static readonly PermissionCode _edit = PermissionCode.FromTrusted("config.synoptics.edit");

    private static readonly PermissionCode _publish = PermissionCode.FromTrusted("config.publish");

    public static PermissionCode For(ConfigAccess access) => access switch
    {
        ConfigAccess.View => _view,
        ConfigAccess.Edit => _edit,
        _ => _publish,
    };
}
