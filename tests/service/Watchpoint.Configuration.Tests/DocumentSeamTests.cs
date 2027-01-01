using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Drafts;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Xunit;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Configuration.Tests;

/// <summary>What a document type may say beyond its references (T6.01): soft references, files, and the rollback it is checked for.</summary>
public sealed class DocumentSeamTests
{
    private const string Type = "test.plan";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CFG_U_111_A_soft_reference_blocks_neither_delete_nor_publish_and_an_import_only_warns()
    {
        var plans = new PlanType();
        var h = new ConfigHarness(extra: plans);
        var draft = await h.NewDraftAsync();

        draft = await h.SetAsync(draft, Type, 1, EntryOperation.Create, $$"""{ "points": "{{ConfigHarness.Id(7)}}" }""");

        Assert.Empty(draft.Problems);
        var report = (await h.ImportExport.ImportAsync(
            new ConfigBundle(h.Time.GetUtcNow(), new BundleSite(ConfigHarness.Id(90), "other"),
                [new BundleObject(Type, ConfigHarness.Id(2), 1, ConfigHarness.Doc($$"""{ "points": "{{ConfigHarness.Id(7)}}" }"""))]),
            new ImportRequest(ImportMode.OtherSite, DryRun: true), ConfigHarness.Alice, Ct)).ShouldBeSuccess();
        var missing = Assert.Single(report.UnmappedReferences);
        Assert.Equal(ProblemSeverity.Warning, missing.Severity);
        Assert.Equal("/points", missing.Path);
    }

    [Fact]
    public async Task CFG_U_112_A_draft_references_the_files_of_its_documents_until_it_ends()
    {
        var plans = new PlanType();
        var files = new FakeFiles();
        var types = new ConfigHarness(extra: plans).Types;
        var repository = new InMemoryDraftRepository(new DraftFiles(types, files, files));
        var h = new ConfigHarness(extra: plans);
        var drafts = new DraftService(repository, types, h.Authorizer, new DraftSecrets(h.Vault), h.Validator, h.Settings, TimeProvider.System);
        var file = files.Add("synoptic.plan");
        var sensitive = files.Add("video.export");
        var draft = (await drafts.CreateAsync(Kernel.Text.LocalizedName.Of("d"), ConfigHarness.Alice, Ct)).ShouldBeSuccess();

        var set = (await drafts.SetEntryAsync(draft.Id, ConfigHarness.Alice, draft.Version, Entry(1, file, sensitive, Guid.NewGuid()), Ct)).ShouldBeSuccess();

        Assert.Equal([new FileRef(FileId.From(file), "configuration", "draft", draft.Id.Value, "background")], files.Of(draft.Id.Value));
        plans.Categories = ["synoptic.symbol", "synoptic.plan"];
        set = (await drafts.SetEntryAsync(draft.Id, ConfigHarness.Alice, set.Draft.Version, Entry(1, file, sensitive), Ct)).ShouldBeSuccess();
        Assert.Equal([FileId.From(file)], files.Of(draft.Id.Value).Select(f => f.File));
        var removed = (await drafts.RemoveEntryAsync(draft.Id, ConfigHarness.Alice, set.Draft.Version, set.Entry!.EntryId, Ct)).ShouldBeSuccess();
        Assert.Empty(files.Of(draft.Id.Value));
        (await drafts.SetEntryAsync(draft.Id, ConfigHarness.Alice, removed.Version, Entry(1, file), Ct)).ShouldBeSuccess();
        Assert.Single(files.Of(draft.Id.Value));
        (await drafts.DiscardAsync(draft.Id, ConfigHarness.Alice, Ct)).ShouldBeSuccess();
        Assert.Empty(files.Of(draft.Id.Value));
    }

    [Fact]
    public async Task CFG_U_113_A_module_knows_that_a_draft_undoes_a_version_and_can_read_the_live_document()
    {
        var plans = new PlanType();
        var h = new ConfigHarness(extra: plans);
        plans.Live[ConfigHarness.Id(1)] = new ConfigDocument(new ConfigObjectRef(Type, ConfigHarness.Id(1)), 1, ConfigHarness.Doc("""{ "title": "live" }"""));
        var draft = await h.NewDraftAsync();

        await h.SetAsync(draft, Type, 1, EntryOperation.Update, """{ "title": "new" }""", 1);

        Assert.False(plans.SawRollback);
        Assert.Equal("live", plans.SawLive);
        var rollback = (await h.Drafts.CreateCoreAsync(Kernel.Text.LocalizedName.Of("undo"), ConfigHarness.Alice, false, Ct, new DraftRollback(1, false))).ShouldBeSuccess();
        await h.SetAsync(rollback, Type, 1, EntryOperation.Update, """{ "title": "old" }""", 1);
        Assert.True(plans.SawRollback);
    }

    private static EntryRequest Entry(long n, params Guid[] files) => new(
        ConfigHarness.Ref(Type, n), EntryOperation.Create, null, JsonSerializer.SerializeToElement(new { files }));

    /// <summary>A type whose documents point softly at <c>points</c> and use the files of <c>files</c> as backgrounds.</summary>
    [Fact]
    public async Task CFG_U_185_A_document_takes_the_spelling_of_its_type_when_it_comes_in()
    {
        var h = new ConfigHarness(extra: new PlanType());
        var draft = await h.NewDraftAsync();

        await h.SetAsync(draft, Type, 1, EntryOperation.Create, """{ "title": "Left", "kind": "Left", "more": [1, null], "side": "Left" }""");

        var stored = (await h.Drafts.GetAsync(draft.Id, ConfigHarness.Alice, Ct)).ShouldBeSuccess().Entries.Single().Content!.Value;
        Assert.Equal("""{"title":"Left","kind":"left","more":[1,null],"side":"Left"}""", stored.GetRawText());

        // The same document as the live one, in another spelling: nothing to import.
        var plans = new PlanType();
        plans.Live[ConfigHarness.Id(2)] = new ConfigDocument(new ConfigObjectRef(Type, ConfigHarness.Id(2)), 1, ConfigHarness.Doc("""{ "title": "a", "kind": "left" }"""));
        var report = (await new ConfigHarness(extra: plans).ImportExport.ImportAsync(
            new ConfigBundle(h.Time.GetUtcNow(), new BundleSite(ConfigHarness.Id(90), "same"), [new BundleObject(Type, ConfigHarness.Id(2), 1, ConfigHarness.Doc("""{ "title": "a", "kind": "Left" }"""))]),
            new ImportRequest(ImportMode.SameSite, DryRun: true), ConfigHarness.Alice, Ct)).ShouldBeSuccess();
        Assert.Equal(ImportAction.Unchanged, Assert.Single(report.Items).Action);
    }

    private sealed class PlanType : IConfigurableObjectType
    {
        /// <summary>A type that writes its member <c>kind</c> in small letters.</summary>
        public JsonElement Respell(JsonElement content) => DocumentSpelling.Take(content, c =>
        {
            var written = JsonObject.Create(c)!;
            if (c.TryGetProperty("kind", out var kind))
            {
                written["kind"] = kind.GetString()!.ToLowerInvariant();
            }

            written.Remove("side");
            return JsonDocument.Parse(written.ToJsonString()).RootElement;
        });

        public Dictionary<Guid, ConfigDocument> Live { get; } = [];

        public IReadOnlyList<string> Categories { get; set; } = ["synoptic.plan"];

        public bool SawRollback { get; private set; }

        public string? SawLive { get; private set; }

        public string Type => DocumentSeamTests.Type;

        public string Module => "Test";

        public bool SupportsSoftLock => false;

        public bool Tabular => false;

        public JsonElement? Schema => null;

        public PermissionCode PermissionFor(ConfigAccess access) => PermissionCode.FromTrusted("config.test.edit");

        public Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct) => Task.FromResult(Live.GetValueOrDefault(id));

        public async IAsyncEnumerable<ConfigDocument> ListAsync(ConfigListQuery query, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            foreach (var document in Live.Values)
            {
                yield return document;
            }
        }

        public async ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct)
        {
            SawRollback = draft.IsRollback;
            SawLive = (await draft.GetLiveAsync(entry.Ref, ct)) is { } live ? live.Content.GetProperty("title").GetString() : null;
            return [];
        }

        public IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content) => [];

        public IReadOnlyList<ConfigObjectRef> GetSoftReferences(JsonElement content) =>
            content.TryGetProperty("points", out var points) ? [new ConfigObjectRef("registry.location", points.GetGuid())] : [];

        public IReadOnlyList<ConfigFileUse> GetFiles(JsonElement content) =>
            content.TryGetProperty("files", out var files) ? [.. files.EnumerateArray().Select(f => new ConfigFileUse(f.GetGuid(), Categories, "background"))] : [];
    }

    private sealed class FakeFiles : IFileStore, IFileReferences
    {
        private readonly Dictionary<Guid, string> _files = [];
        private readonly Dictionary<Guid, IReadOnlyList<FileRef>> _references = [];

        public Guid Add(string category)
        {
            var id = Guid.CreateVersion7();
            _files[id] = category;
            return id;
        }

        public IReadOnlyList<FileRef> Of(Guid entity) => _references.GetValueOrDefault(entity, []);

        public Task<Result<FileInfo>> GetInfoAsync(FileId id, CancellationToken ct) => Task.FromResult(_files.TryGetValue(id.Value, out var category)
            ? (Result<FileInfo>)new FileInfo(id, "f", "image/png", 1, new string('0', 64), new FileCategory(category, "Test", 1, new HashSet<string>()),
                null, "Test", DateTimeOffset.UnixEpoch, null, new Dictionary<string, string>(), FileState.Available)
            : Error.Create(ErrorKind.NotFound, "files.file.not_found"));

        public Task<Result> ReplaceForEntityAsync(string ownerModule, string entityType, Guid entityId, IReadOnlyList<FileRef> references,
            DbConnection? connection, DbTransaction? transaction, CancellationToken ct)
        {
            _references[entityId] = references;
            return Task.FromResult(Result.Success());
        }

        public Task<Result> AddAsync(FileRef reference, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> RemoveAsync(FileRef reference, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<Watchpoint.Files.Contracts.FileInfo>> FilesOfAsync(string ownerModule, string entityType, Guid entityId, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<FileRef>> GetAsync(FileId file, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<FileInfo>> PutAsync(NewFile file, Stream content, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<FileInfo>> ListAsync(string category, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<FileContent>> OpenAsync(FileId id, ByteRange? range, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> DeleteAsync(FileId id, string reason, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<FileInfo>> CopyAsync(FileId id, string targetCategory, string? newName, CancellationToken ct) => throw new NotSupportedException();
    }
}
