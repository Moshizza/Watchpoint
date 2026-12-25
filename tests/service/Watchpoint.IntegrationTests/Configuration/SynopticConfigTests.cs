using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Kernel.Ids;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

public sealed partial class ModuleConfigIntegrationTests
{
    [Fact]
    [Trait("spec", "SYN")]
    public async Task SYN_I_001_A_plan_is_drafted_published_and_rolled_back_with_its_files_in_the_database()
    {
        await using var node = await StartAsync("syn-i001", new FilesModule(), new SynopticsModule());
        var files = node.Services.GetRequiredService<IFileStore>();
        node.Services.GetRequiredService<IFileCategories>().Register(new FileCategory("synoptic.plan", "synoptics", 1000, new HashSet<string> { "image/png" }));
        async Task<FileId> PutAsync(byte fill) => (await files.PutAsync(new NewFile("plan.png", "image/png", "synoptic.plan", null, "test"),
            new MemoryStream([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0, 1, 0, 0, 0, 1, fill]), Ct)).Value.Id;
        var (first, second) = (await PutAsync(1), await PutAsync(2));
        var plan = Guid.CreateVersion7();
        var layer = Guid.CreateVersion7();
        string Plan(FileId background) => $$$"""
            {"schemaVersion":1,"id":"{{{plan}}}","kind":"plan","name":{"en":"Ground floor"},
             "canvas":{"width":100,"height":100,"background":{"file":"{{{background.Value}}}","kind":"image"}},
             "layers":[{"id":"{{{layer}}}","name":{"en":"Devices"}}],"elements":[]}
            """;
        Task<long> ReferencesAsync(FileId file, string owner, string entity) => node.ScalarAsync<long>(
            "SELECT count(*) FROM wp_files.file_refs WHERE file_id = @f AND owner_module = @o AND entity_type = @e", Ct, ("f", file.Value), ("o", owner), ("e", entity));

        // The draft holds its file from the moment the entry is stored.
        var draft = await DraftAsync(node, ("synoptics.document", plan, EntryOperation.Create, Plan(first)));
        draft.Problems.ShouldBeEmpty();
        (await ReferencesAsync(first, "configuration", "draft")).ShouldBe(1);

        (await TryPublishAsync(node, draft)).IsSuccess.ShouldBeTrue(node.Problems());
        (await ReferencesAsync(first, "configuration", "draft")).ShouldBe(0);
        (await ReferencesAsync(first, "synoptics", "document")).ShouldBe(1);
        (await node.ScalarAsync<long>("SELECT version FROM wp_synoptics.documents WHERE id = @id", Ct, ("id", plan))).ShouldBe(1);

        await PublishAsync(node, ("synoptics.document", plan, EntryOperation.Update, Plan(second)));
        (await ReferencesAsync(first, "synoptics", "document")).ShouldBe(0);
        (await ReferencesAsync(first, "synoptics", "publish")).ShouldBe(1, "a rollback finds it");

        await RollbackAsync(node, 2);
        (await ReferencesAsync(first, "synoptics", "document")).ShouldBe(1);
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_synoptics.documents WHERE content->'canvas'->'background'->>'file' = @f", Ct,
            ("f", first.Value.ToString()))).ShouldBe(1);
    }
}
