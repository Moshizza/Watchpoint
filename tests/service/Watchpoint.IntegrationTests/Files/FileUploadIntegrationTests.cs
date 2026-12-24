using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.IntegrationTests.Files;

/// <summary>A large resumable upload over HTTP (spec FIL §12).</summary>
[Trait("layer", "I")]
[Trait("spec", "FIL")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class FileUploadIntegrationTests(PostgresContainerFixture postgres)
{
    private const string Category = "test.large";
    private const int Chunk = 8 * 1024 * 1024;
    private const int Chunks = 25; // 200 MB

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FIL_I_001_A_200_MB_upload_is_interrupted_resumed_streamed_and_read_back_in_the_middle()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "fil-i001", new NodeOptions([new FilesModule()],
            new Dictionary<string, string?> { ["Files:MinFreeBytes"] = "0" }, services => services.AddSingleton<IFileAccessPolicy, AllowAll>()), Ct);
        node.Services.GetRequiredService<IFileCategories>().Register(
            new FileCategory(Category, "test", 300L * 1024 * 1024, new HashSet<string> { "application/octet-stream" }));
        using var client = node.Http();
        const long Size = (long)Chunk * Chunks;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var i = 0; i < Chunks; i++)
        {
            hash.AppendData(Bytes(i));
        }

        var sha = Convert.ToHexStringLower(hash.GetHashAndReset());
        var created = await client.PostAsJsonAsync("/api/v1/files/uploads",
            new { name = "video.bin", category = Category, size = Size, sha256 = sha, contentType = "application/octet-stream" }, Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var id = (await JsonAsync(created)).GetProperty("uploadId").GetGuid();
        var url = $"/api/v1/files/uploads/{id}";
        var onDisk = Path.Combine(node.Data, "files", "uploads", id.ToString("N"));

        // Streamed: the first half of a chunk is on disk while the request is still open.
        var rest = new TaskCompletionSource();
        var first = client.PutAsync(url, new SlowContent(Bytes(0), 0, Size, rest.Task), Ct);
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            deadline.CancelAfter(TestTimeouts.Container);
            using var poll = new PeriodicTimer(TestTimeouts.PollInterval);
            while (!File.Exists(onDisk) || new System.IO.FileInfo(onDisk).Length < Chunk / 2)
            {
                await poll.WaitForNextTickAsync(deadline.Token);
            }
        }

        first.IsCompleted.ShouldBeFalse();
        rest.SetResult();
        (await first).StatusCode.ShouldBe(HttpStatusCode.OK);

        // A connection that breaks inside a chunk: the chunk does not count.
        await Should.ThrowAsync<HttpRequestException>(() => client.PutAsync(url,
            new SlowContent(Bytes(1), Chunk, Size, Task.FromException(new IOException("cable"))), Ct));
        (await JsonAsync(await client.GetAsync(url, Ct))).GetProperty("received").GetArrayLength().ShouldBe(1);

        for (var i = 1; i < Chunks; i++)
        {
            var response = await client.PutAsync(url, new SlowContent(Bytes(i), (long)i * Chunk, Size, Task.CompletedTask), Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, $"chunk {i}");
        }

        var completed = await client.PostAsync(url + "/complete", null, Ct);
        completed.StatusCode.ShouldBe(HttpStatusCode.Created, await completed.Content.ReadAsStringAsync(Ct));
        var file = (await JsonAsync(completed)).GetProperty("id").GetGuid();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/files/{file}/content");
        const long From = (12L * Chunk) - 500;
        request.Headers.Range = new RangeHeaderValue(From, From + 999);
        var middle = await client.SendAsync(request, Ct);

        middle.StatusCode.ShouldBe(HttpStatusCode.PartialContent);
        byte[] expected = [.. Bytes(11).AsSpan(Chunk - 500), .. Bytes(12).AsSpan(0, 500)];
        (await middle.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(expected);
    }

    private static byte[] Bytes(int chunk)
    {
        var bytes = new byte[Chunk];
        new Random(chunk).NextBytes(bytes);
        return bytes;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(ApiJson.Options, Ct);

    /// <summary>Sends half a chunk, waits for a task (which may fail: a broken connection), then the other half.</summary>
    private sealed class SlowContent : HttpContent
    {
        private readonly byte[] _bytes;
        private readonly Task _rest;

        public SlowContent(byte[] bytes, long offset, long total, Task rest)
        {
            _bytes = bytes;
            _rest = rest;
            Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + bytes.Length - 1, total);
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(_bytes.AsMemory(0, _bytes.Length / 2));
            await stream.FlushAsync();
            await _rest;
            await stream.WriteAsync(_bytes.AsMemory(_bytes.Length / 2));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _bytes.Length;
            return true;
        }
    }

    private sealed class AllowAll : IFileAccessPolicy
    {
        string IFileAccessPolicy.Category => FileUploadIntegrationTests.Category;

        public ValueTask<bool> CanUploadAsync(UploadTarget? target, ICurrentUser user, CancellationToken ct) => ValueTask.FromResult(true);

        public ValueTask<bool> CanReadAsync(FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct) => ValueTask.FromResult(true);

        public ValueTask<bool> CanDeleteAsync(FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct) => ValueTask.FromResult(true);
    }
}
