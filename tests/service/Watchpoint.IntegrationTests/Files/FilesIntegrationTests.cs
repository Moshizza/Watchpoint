using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal.Lifecycle;
using Watchpoint.Host.Modules;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.Kernel.Ids;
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

    [Fact]
    public async Task FIL_I_004_An_upload_the_scanner_finds_infected_is_refused_and_recorded_as_quarantined()
    {
        // Stands in for clamd: INSTREAM, and a threat when the bytes hold the marker. No real scanner runs in CI.
        var marker = "watchpoint-test-threat"u8.ToArray();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var served = ServeAsync(listener, marker);
        await using var node = await ConnectionNode.StartAsync(postgres, "fil-i004", new NodeOptions([new FilesModule()], new Dictionary<string, string?>
        {
            ["Files:MinFreeBytes"] = "0",
            ["Files:Scanner"] = "clamd",
            ["Files:ScannerAddress"] = $"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}",
        }, null), Ct);
        node.Services.GetRequiredService<IFileCategories>().Register(
            new FileCategory(Category, "test", 1_000_000, new HashSet<string> { "application/octet-stream" }));

        var result = await node.Services.GetRequiredService<IFileStore>().PutAsync(
            new NewFile("a.bin", "application/octet-stream", Category, null, "test"), new MemoryStream(marker), Ct);

        result.Error.Code.Value.ShouldBe(FileErrors.Infected);
        await served;
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_files.files WHERE state = 2 AND metadata->>'threat' = 'Test.Threat'", Ct)).ShouldBe(1);
        Directory.Exists(Path.Combine(node.Data, "files", "blobs")).ShouldBeFalse();
    }

    [Fact]
    public async Task FIL_I_006_Collectors_never_remove_a_file_that_gets_a_reference()
    {
        await using var node = await StartAsync("i006");
        var files = Register(node);
        var references = node.Services.GetRequiredService<IFileReferences>();
        var collector = node.Services.GetRequiredService<FileGarbageCollector>();
        List<FileId> stored = [];
        for (var i = 0; i < 40; i++)
        {
            stored.Add((await PutAsync(files, Content((byte)i))).Value.Id);
        }

        // Long enough without a reference to be due.
        (await node.ScalarAsync<long>("WITH aged AS (UPDATE wp_files.files SET created_at = now() - interval '2 days' RETURNING 1) SELECT count(*) FROM aged", Ct))
            .ShouldBe(40);

        var adding = stored.Select(id => Task.Run(() => references.AddAsync(new FileRef(id, "test", "plan", id.Value), Ct), Ct)).ToList();
        var collecting = Enumerable.Range(0, 2).Select(_ => Task.Run(() => collector.RunAsync(Ct), Ct)).ToList();
        var added = await Task.WhenAll(adding);
        await Task.WhenAll(collecting);

        for (var i = 0; i < stored.Count; i++)
        {
            var info = await files.GetInfoAsync(stored[i], Ct);
            info.IsSuccess.ShouldBe(added[i].IsSuccess);
            (await references.GetAsync(stored[i], Ct)).Count.ShouldBe(added[i].IsSuccess ? 1 : 0);
        }
    }

    private static async Task ServeAsync(TcpListener listener, byte[] marker)
    {
        using var client = await listener.AcceptTcpClientAsync(Ct);
        var stream = client.GetStream();
        await stream.ReadExactlyAsync(new byte["zINSTREAM\0".Length], Ct);
        var content = new MemoryStream();
        var length = new byte[4];
        while (true)
        {
            await stream.ReadExactlyAsync(length, Ct);
            var size = BinaryPrimitives.ReadInt32BigEndian(length);
            if (size == 0)
            {
                break;
            }

            var chunk = new byte[size];
            await stream.ReadExactlyAsync(chunk, Ct);
            content.Write(chunk);
        }

        var found = content.ToArray().AsSpan().IndexOf(marker) >= 0;
        await stream.WriteAsync(found ? "stream: Test.Threat FOUND\0"u8.ToArray() : "stream: OK\0"u8.ToArray(), Ct);
    }

    private static byte[] Content(byte fill)
    {
        var bytes = new byte[200_000];
        Array.Fill(bytes, fill);
        ((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0, 1, 0, 0, 0, 1]).CopyTo(bytes);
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
