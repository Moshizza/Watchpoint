using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Files.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Files;

/// <summary>The file store on a real node with PostgreSQL (spec FIL §12).</summary>
[Trait("layer", "I")]
[Trait("spec", "FIL")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class FilesIntegrationTests(PostgresContainerFixture postgres)
{
    private const string Category = "test.blob";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FIL_I_002_Concurrent_identical_uploads_are_stored_once_without_corruption_and_keep_the_quota()
    {
        await using var node = await StartAsync("i002");
        var files = Register(node, quota: 10 * Content(1).Length);
        var bytes = Content(1);

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => PutAsync(files, bytes), Ct)));

        var stored = results.Where(r => r.IsSuccess).ToList();
        stored.Count.ShouldBe(10);
        results.Where(r => !r.IsSuccess).ShouldAllBe(r => r.Error.Code.Value == FileErrors.QuotaExceeded);
        Directory.GetFiles(Path.Combine(node.Data, "files", "blobs"), "*", SearchOption.AllDirectories).Length.ShouldBe(1);
        Directory.GetFiles(Path.Combine(node.Data, "files", "tmp")).ShouldBeEmpty();
        await using var content = (await files.OpenAsync(stored[0].Value.Id, null, Ct)).Value;
        var read = new MemoryStream();
        await content.Stream.CopyToAsync(read, Ct);
        read.ToArray().ShouldBe(bytes);
    }

    [Fact]
    public async Task FIL_I_003_A_write_cut_off_by_a_crash_is_removed_at_start_and_left_no_blob()
    {
        await using var node = await StartAsync("i003");
        var files = Register(node);
        var kept = (await PutAsync(files, Content(1))).Value;

        // What a killed process leaves: half an upload in tmp, never renamed, with no row.
        var leftover = Path.Combine(node.Data, "files", "tmp", Guid.CreateVersion7().ToString("N"));
        await File.WriteAllBytesAsync(leftover, Content(2).AsMemory(0, 1000), Ct);

        await node.RestartAsync(Ct);

        File.Exists(leftover).ShouldBeFalse();
        Directory.GetFiles(Path.Combine(node.Data, "files", "blobs"), "*", SearchOption.AllDirectories).Length.ShouldBe(1);
        var after = Register(node);
        (await after.GetInfoAsync(kept.Id, Ct)).Value.Sha256.ShouldBe(kept.Sha256);
    }

    private static byte[] Content(byte fill)
    {
        var bytes = new byte[200_000];
        Array.Fill(bytes, fill);
        ((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]).CopyTo(bytes);
        return bytes;
    }

    private static Task<Kernel.Results.Result<Watchpoint.Files.Contracts.FileInfo>> PutAsync(IFileStore files, byte[] bytes) =>
        files.PutAsync(new NewFile("a.png", "image/png", Category, null, "test"), new MemoryStream(bytes), Ct);

    private static IFileStore Register(ConnectionNode node, long? quota = null)
    {
        node.Services.GetRequiredService<IFileCategories>().Register(
            new FileCategory(Category, "test", 1_000_000, new HashSet<string> { "image/png" }, QuotaBytes: quota));
        return node.Services.GetRequiredService<IFileStore>();
    }

    private Task<ConnectionNode> StartAsync(string name) => ConnectionNode.StartAsync(postgres, "fil-" + name,
        new NodeOptions([new FilesModule()], new Dictionary<string, string?> { ["Files:MinFreeBytes"] = "0" }, null), Ct);
}
