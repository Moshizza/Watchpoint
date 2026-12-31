using System.Data.Common;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

public sealed partial class SynopticConfigIntegrationTests
{
    [Fact]
    [Trait("spec", "FIL")]
    public async Task FIL_I_005_References_follow_the_published_versions_and_a_refused_publish_leaves_them()
    {
        var plans = new PlanModule();
        await using var node = await StartAsync("fil-i005", [], services => services.AddSingleton<IConfigApplier>(sp =>
        {
            plans.References = sp.GetRequiredService<IFileReferences>();
            return plans;
        }), new FilesModule());
        node.Services.GetRequiredService<IConfigObjectTypeRegistry>().Register(plans);
        node.Services.GetRequiredService<IFileCategories>().Register(new FileCategory("test.plan", "TestPlans", 1000, new HashSet<string> { "image/png" }));
        var files = node.Services.GetRequiredService<IFileStore>();
        async Task<FileId> PutAsync(byte fill) => (await files.PutAsync(new NewFile("plan.png", "image/png", "test.plan", null, "test"),
            new MemoryStream([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0, 1, 0, 0, 0, 1, fill]), Ct)).Value.Id;
        var (first, second, third) = (await PutAsync(1), await PutAsync(2), await PutAsync(3));
        var entity = Guid.CreateVersion7();
        async Task<FileId[]> ReferencedAsync()
        {
            List<FileId> referenced = [];
            foreach (var file in (FileId[])[first, second, third])
            {
                if ((await plans.References!.GetAsync(file, Ct)).Count > 0)
                {
                    referenced.Add(file);
                }
            }

            return [.. referenced];
        }

        static string Plan(FileId file) => $$"""{"file":"{{file.Value}}"}""";

        await PublishAsync(node, (PlanModule.Name, entity, EntryOperation.Create, Plan(first)));
        (await ReferencedAsync()).ShouldBe([first]);
        await PublishAsync(node, (PlanModule.Name, entity, EntryOperation.Update, Plan(second)));
        (await ReferencedAsync()).ShouldBe([second]);

        // A later module refuses: the references written in the publish transaction go with it.
        await RefuseLaterAsync(node, (PlanModule.Name, entity, EntryOperation.Update, Plan(third)));
        (await ReferencedAsync()).ShouldBe([second]);

        // Rollback of the second version.
        await RollbackAsync(node, 2);
        (await ReferencedAsync()).ShouldBe([first]);
    }

    /// <summary>A module like the synoptics: a document that names a file, referenced in the publish transaction.</summary>
    private sealed class PlanModule : IConfigurableObjectType, IConfigApplier
    {
        public const string Name = "test.plan";
        private readonly Dictionary<Guid, ConfigDocument> _live = [];

        public IFileReferences? References { get; set; }

        public string Type => Name;

        public string Module => "TestPlans";

        public JsonElement? Schema => null;

        public bool SupportsSoftLock => false;

        public bool Tabular => false;

        public PermissionCode PermissionFor(ConfigAccess access) => PermissionCode.FromTrusted("config.publish");

        public Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct) => Task.FromResult(_live.GetValueOrDefault(id));

        public async IAsyncEnumerable<ConfigDocument> ListAsync(ConfigListQuery query, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            foreach (var document in _live.Values)
            {
                yield return document;
            }
        }

        public ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<Problem>>([]);

        public IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content) => [];

        public async Task<Result<IReadOnlyList<AppliedEntry>>> PrepareApplyAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection,
            DbTransaction transaction, ConfigApplyContext context, CancellationToken ct)
        {
            List<AppliedEntry> applied = [];
            foreach (var entry in entries)
            {
                var file = FileId.From(entry.Content!.Value.GetProperty("file").GetGuid());
                var replaced = await References!.ReplaceForEntityAsync("TestPlans", "plan", entry.Ref.Id,
                    [new FileRef(file, "TestPlans", "plan", entry.Ref.Id)], connection, transaction, ct);
                if (!replaced.IsSuccess)
                {
                    return replaced.Error;
                }

                var before = _live.GetValueOrDefault(entry.Ref.Id);
                applied.Add(new AppliedEntry(entry.Ref, entry.Operation, (before?.Version ?? 0) + 1, before?.Content, entry.Content));
            }

            return applied;
        }

        public ValueTask CompleteApplyAsync(IReadOnlyList<AppliedEntry> applied, ConfigApplyContext context, CancellationToken ct)
        {
            foreach (var entry in applied)
            {
                _live[entry.Ref.Id] = new ConfigDocument(entry.Ref, entry.NewVersion, entry.After!.Value.Clone());
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask ReloadAsync(IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct) => ValueTask.CompletedTask;
    }
}
