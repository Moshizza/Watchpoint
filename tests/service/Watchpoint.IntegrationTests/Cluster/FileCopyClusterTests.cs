using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Files;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal.Lifecycle;
using Watchpoint.Host.Modules;
using Watchpoint.Hosting;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.Kernel.Ids;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>Files on every node, with real event log servers and PostgreSQL (spec CLU §10, FIL §8).</summary>
[Trait("layer", "I")]
[Trait("spec", "CLU")]
[Collection(SerialTiming.Name)]
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class FileCopyClusterTests(PostgresContainerFixture postgres)
{
    private const string Category = "test.blob";
    private const string LargeCategory = "test.large";
    private const string Bucket = "t_files";

    private static readonly TimeSpan _patience = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_I_014_A_file_written_on_one_node_is_read_on_another_after_the_first_one_died()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);
        var members = new Members();
        await using var a = await ConnectionNode.StartAsync(postgres, "clu-i014", Options(nats.Urls, members), Ct);
        await using var b = await a.StartSecondAsync(Options(nats.Urls, members), Ct);
        var (filesA, filesB) = (Register(a), Register(b));

        // Read on the other node at once: that is an upload followed by an import there (CFG §10.1).
        var first = Content(3_000_000, 1);
        var one = await PutAsync(filesA, first);
        (await ReadAsync(filesB, one)).ShouldBe(first);

        // The server that has the bucket dies, then the node that has the file.
        var bucketOn = await ServerOfAsync(nats, "OBJ_" + Bucket);
        nats.Kill(bucketOn);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var second = Content(3_000_000, 2);
        var two = await PutAsync(filesA, second);
        await Eventually.UntilAsync(() => File.Exists(PathOf(b, two)), timeout: _patience, because: "every node has a copy without anybody reading it", ct: Ct);
        TestContext.Current.TestOutputHelper?.WriteLine($"The copy was there {watch.Elapsed.TotalSeconds:0} s after a server died.");
        members.Leave(a.Services.GetRequiredService<NodeSettings>().Node.Id);

        (await ReadAsync(filesB, two)).ShouldBe(second);
        (await ReadAsync(filesB, one)).ShouldBe(first);

        // Nothing stays on the way.
        await using var transport = Transport(nats.Urls, members, () => NodeId.New());
        await Eventually.UntilAsync(async () => (await transport.ListAsync(Ct))?.Hashes.Count == 0, timeout: _patience, because: "the bucket is empty", ct: Ct);
    }

    [Fact]
    public async Task CLU_I_033_The_bucket_keeps_to_its_limit_and_gives_what_was_put_in()
    {
        await using var nats = await NatsTestCluster.StartAsync(1, Ct);
        var members = new Members();
        await using var a = Transport(nats.Urls, members, () => NodeId.New());
        await using var b = Transport(nats.Urls, members, () => NodeId.New());
        var news = new TaskCompletionSource();
        b.News += () => news.TrySetResult();

        (await a.ListAsync(Ct))!.Hashes.ShouldBeEmpty();
        (await b.ListAsync(Ct))!.Capacity.ShouldBe(ObjectStoreTransport.SmallestBucket);
        var content = Content(1_000_000, 3);
        await a.SendAsync("x", new MemoryStream(content), Ct);
        await Eventually.UntilAsync(
            async () =>
            {
                await a.NotifyAsync(Ct);
                return news.Task.IsCompleted;
            },
            timeout: _patience, because: "the other node hears of it", ct: Ct);

        (await b.ListAsync(Ct))!.Hashes.ShouldBe(["x"]);
        await using (var read = (await b.OpenAsync("x", Ct))!)
        {
            var bytes = new MemoryStream();
            await read.CopyToAsync(bytes, Ct);
            bytes.ToArray().ShouldBe(content);
        }

        // Closed in the middle: it waits for nobody.
        await using (var read = (await b.OpenAsync("x", Ct))!)
        {
            await read.ReadExactlyAsync(new byte[10], Ct);
        }

        // Many small ones: one question finds them all, and nothing of them stays.
        for (var i = 0; i < 300; i++)
        {
            await a.SendAsync($"small-{i}", new MemoryStream([1]), Ct);
        }

        (await b.ListAsync(Ct))!.Hashes.Count.ShouldBe(301);
        for (var i = 0; i < 300; i++)
        {
            await b.RemoveAsync($"small-{i}", Ct);
        }

        await b.RemoveAsync("x", Ct);
        await a.RemoveAsync("x", Ct);
        (await a.OpenAsync("x", Ct)).ShouldBeNull();
        (await a.ListAsync(Ct))!.Hashes.ShouldBeEmpty();

        // More than the bucket holds is refused; the event log on the same servers keeps its room.
        var refused = await Should.ThrowAsync<NatsException>(async () => await a.SendAsync("large", new Zeros(ObjectStoreTransport.SmallestBucket + 1), Ct));
        TestContext.Current.TestOutputHelper?.WriteLine(refused.Message);
        await using (var client = new NatsConnection(NatsOpts.Default with { Url = nats.Urls }))
        {
            (await new NatsJSContext(client).GetStreamAsync("OBJ_" + Bucket, cancellationToken: Ct)).Info.State.Bytes.ShouldBeLessThan(1_000_000, "half an object takes no room");
        }

        (await a.ListAsync(Ct))!.Hashes.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task CLU_I_045_Content_whose_parts_are_taken_off_the_way_while_it_is_read_ends_the_reading(ulong partsLeft)
    {
        await using var nats = await NatsTestCluster.StartAsync(1, Ct);
        await using var transport = Transport(nats.Urls, new Members(), () => NodeId.New());
        await transport.SendAsync("x", new MemoryStream(Content(1_000_000, 4)), Ct);

        // The other node clears the way: what the object is was read already, its parts go.
        await using (var client = new NatsConnection(NatsOpts.Default with { Url = nats.Urls }))
        {
            await new NatsJSContext(client).PurgeStreamAsync("OBJ_" + Bucket, new StreamPurgeRequest { Filter = $"$O.{Bucket}.C.>", Keep = partsLeft }, Ct);
        }

        await using var read = (await transport.OpenAsync("x", Ct))!;
        await Should.ThrowAsync<InvalidDataException>(async () => await read.CopyToAsync(Stream.Null, Ct).WaitAsync(_patience, Ct));
    }

    [Fact]
    public async Task CLU_I_035_Two_nodes_purge_the_same_files_at_once_and_no_content_stays_on_either()
    {
        await using var nats = await NatsTestCluster.StartAsync(1, Ct);
        var members = new Members();
        await using var a = await ConnectionNode.StartAsync(postgres, "clu-i035", Options(nats.Urls, members), Ct);
        await using var b = await a.StartSecondAsync(Options(nats.Urls, members), Ct);
        var (filesA, filesB) = (Register(a), Register(b));

        // Every content in two files, one of each node, and one that stays.
        List<Watchpoint.Files.Contracts.FileInfo> gone = [];
        for (var i = 0; i < 30; i++)
        {
            gone.Add(await PutAsync(filesA, Content(1000, i)));
            gone.Add(await PutAsync(filesB, Content(1000, i)));
        }

        var kept = await PutAsync(filesA, Content(1000, 99));
        await BothHaveAsync(a, b, [.. gone, kept]);
        foreach (var file in gone)
        {
            (await filesA.DeleteAsync(file.Id, "test", Ct)).IsSuccess.ShouldBeTrue();
        }

        await a.ScalarAsync<int>("UPDATE wp_files.files SET deleted_at = deleted_at - interval '8 days' WHERE deleted_at IS NOT NULL RETURNING 1", Ct);
        var (gcA, gcB) = (a.Services.GetRequiredService<FileGarbageCollector>(), b.Services.GetRequiredService<FileGarbageCollector>());
        var first = await Task.WhenAll(Task.Run(() => gcA.RunAsync(Ct), Ct), Task.Run(() => gcB.RunAsync(Ct), Ct));
        first.Sum(r => r.Purged).ShouldBe(60, "each file once, whoever was faster");

        // An order that came after the other node had looked is for its next pass.
        await gcA.RunAsync(Ct);
        await gcB.RunAsync(Ct);

        foreach (var node in new[] { a, b })
        {
            Directory.GetFiles(Path.Combine(node.Data, "files", "blobs"), "*", SearchOption.AllDirectories).ShouldBe([PathOf(node, kept)]);
            (await node.Services.GetRequiredService<FileIntegrityCheck>().RunAsync(Ct)).ShouldBe(0);
        }

        var statistics = await a.Services.GetRequiredService<IFileStatistics>().SampleAsync(Ct);
        (statistics.Unknown, statistics.UnknownUntil, statistics.OpenPurges.Count, statistics.IntegrityIssues).ShouldBe((0, null, 0, 0));

        // The numbers of health, with a node that is away and content nobody knows.
        await a.ScalarAsync<int>("INSERT INTO wp_files.blobs (node_id, sha256, revision, purge_at, unknown_since) VALUES "
            + $"('{Guid.NewGuid()}', '{new string('0', 64)}', 0, now() - interval '1 day', now()) RETURNING 1", Ct);
        statistics = await a.Services.GetRequiredService<IFileStatistics>().SampleAsync(Ct);
        (statistics.Unknown, statistics.OpenPurges.Single().Contents).ShouldBe((1, 1));
        statistics.UnknownUntil.ShouldNotBeNull();
    }

    [Fact]
    public async Task CLU_I_036_A_file_larger_than_the_bucket_gets_to_the_other_node()
    {
        const long Size = 300_000_000;
        await using var nats = await NatsTestCluster.StartAsync(1, Ct);
        var members = new Members();
        await using var a = await ConnectionNode.StartAsync(postgres, "clu-i036", Options(nats.Urls, members), Ct);
        await using var b = await a.StartSecondAsync(Options(nats.Urls, members), Ct);
        var (filesA, filesB) = (Register(a), Register(b));
        await using var transport = Transport(nats.Urls, members, () => NodeId.New());
        (await transport.ListAsync(Ct))!.Capacity.ShouldBeLessThan(Size);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var file = (await filesA.PutAsync(new NewFile("large.bin", "application/octet-stream", LargeCategory, null, "test"), new Zeros(Size), Ct)).Value;
        long most = 0;
        await Eventually.UntilAsync(
            async () =>
            {
                most = Math.Max(most, (await transport.ListAsync(Ct))?.Used ?? 0);
                return File.Exists(PathOf(b, file));
            },
            timeout: _patience, because: "it comes in pieces", ct: Ct);
        TestContext.Current.TestOutputHelper?.WriteLine($"{Size} bytes after {watch.Elapsed.TotalSeconds:0} s, at most {most} on the way.");

        await using (var opened = (await filesB.OpenAsync(file.Id, null, Ct)).Value)
        {
            Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(opened.Stream, Ct)).ShouldBe(file.Sha256);
        }

        most.ShouldBeInRange(1, ObjectStoreTransport.SmallestBucket);
        await Eventually.UntilAsync(async () => (await transport.ListAsync(Ct))?.Hashes.Count == 0, timeout: _patience, because: "the bucket is empty", ct: Ct);
        Directory.GetFiles(Path.Combine(b.Data, "files", "pieces")).ShouldBeEmpty();
    }

    private static NodeOptions Options(string urls, Members members) => new(
        [new FilesModule()],
        new Dictionary<string, string?> { ["Files:MinFreeBytes"] = "0", ["Files:CopyBytesPerSecond"] = "209715200" },
        services => services.AddSingleton<IFileTransport>(sp => Transport(urls, members, () => NodeId.From(sp.GetRequiredService<NodeSettings>().Node.Id), sp.GetRequiredService<ILoggerFactory>())));

    private static ObjectStoreTransport Transport(string urls, Members members, Func<NodeId> self, ILoggerFactory? logs = null)
    {
        var id = self();
        if (logs is not null)
        {
            members.Join(id);
        }

        var settings = new ClusterSettings { BucketPrefix = "t_", FileTransportBytes = ObjectStoreTransport.SmallestBucket };
        return new ObjectStoreTransport(() => NatsOpts.Default with { Url = urls }, settings, new Seen(id, members), TimeProvider.System,
            (logs ?? Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance).CreateLogger("files"))
        {
            RenewAfter = TimeSpan.FromSeconds(5),
        };
    }

    private static IFileStore Register(ConnectionNode node)
    {
        var categories = node.Services.GetRequiredService<IFileCategories>();
        categories.Register(new FileCategory(Category, "test", 10_000_000, new HashSet<string> { "application/octet-stream" }));
        categories.Register(new FileCategory(LargeCategory, "test", 1_000_000_000, new HashSet<string> { "application/octet-stream" }));
        return node.Services.GetRequiredService<IFileStore>();
    }

    private static async Task<Watchpoint.Files.Contracts.FileInfo> PutAsync(IFileStore files, byte[] bytes) =>
        (await files.PutAsync(new NewFile("a.bin", "application/octet-stream", Category, null, "test"), new MemoryStream(bytes), Ct)).Value;

    private static async Task<byte[]> ReadAsync(IFileStore files, Watchpoint.Files.Contracts.FileInfo file)
    {
        var opened = await files.OpenAsync(file.Id, null, Ct);
        opened.IsSuccess.ShouldBeTrue(opened.IsSuccess ? null : opened.Error.Code.Value);
        await using var content = opened.Value;
        var bytes = new MemoryStream();
        await content.Stream.CopyToAsync(bytes, Ct);
        return bytes.ToArray();
    }

    private static string PathOf(ConnectionNode node, Watchpoint.Files.Contracts.FileInfo file) =>
        Path.Combine(node.Data, "files", "blobs", file.Sha256[..2], file.Sha256[2..4], file.Sha256);

    /// <summary>Waits until both nodes have all of them, and says what the database knows of those that are missing.</summary>
    private static async Task BothHaveAsync(ConnectionNode a, ConnectionNode b, IReadOnlyList<Watchpoint.Files.Contracts.FileInfo> files)
    {
        List<(ConnectionNode Node, string Sha256)> Missing() =>
            [.. new[] { a, b }.SelectMany(n => files.DistinctBy(f => f.Sha256).Where(f => !File.Exists(PathOf(n, f))).Select(f => (n, f.Sha256)))];
        try
        {
            await Eventually.UntilAsync(() => Missing().Count == 0, timeout: _patience, because: "both have all", ct: Ct);
        }
        catch (Watchpoint.Testing.TestAssertionException ex)
        {
            var said = new System.Text.StringBuilder(ex.Message);
            foreach (var (node, sha256) in Missing())
            {
                said.AppendLine().Append(System.Globalization.CultureInfo.InvariantCulture, $"{(node == a ? "a" : "b")} ({node.Services.GetRequiredService<NodeSettings>().Node.Id}) lacks {sha256}: ")
                    .Append(await node.ScalarAsync<string>($"SELECT coalesce(json_agg(b)::text, 'no row') FROM wp_files.blobs b WHERE sha256 = '{sha256}'", Ct));
            }

            throw new Watchpoint.Testing.TestAssertionException(said.ToString());
        }
    }

    private static async Task<int> ServerOfAsync(NatsTestCluster nats, string stream)
    {
        await using var client = new NatsConnection(NatsOpts.Default with { Url = nats.Urls });
        var leader = (await new NatsJSContext(client).GetStreamAsync(stream, cancellationToken: Ct)).Info.Cluster!.Leader!;
        return Enumerable.Range(0, nats.Size).Single(i => leader == NatsTestCluster.Name(i));
    }

    private static byte[] Content(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    /// <summary>The nodes that run.</summary>
    private sealed class Members
    {
        private volatile IReadOnlyList<NodeInfo> _all = [];

        public IReadOnlyList<NodeInfo> All => _all;

        public void Join(NodeId id) => _all =
            [.. _all, new NodeInfo(id, "n", new HashSet<NodeRole>(), NodeState.Active, "1.0.0", [], "linux", DateTimeOffset.UtcNow, NodeLoad.Empty)];

        public void Leave(Guid id) => _all = [.. _all.Where(m => m.Id.Value != id)];
    }

    private sealed class Seen(NodeId self, Members members) : IClusterMembership
    {
        public event Action<MembershipChange>? Changed
        {
            add { }
            remove { }
        }

        public event Action<bool>? QuorumChanged
        {
            add { }
            remove { }
        }

        public NodeId Self => self;

        public IReadOnlyList<NodeInfo> Members => members.All;

        public bool HasQuorum => true;
    }

    private sealed class Zeros(long length) : Stream
    {
        private long _left = length;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get; set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = (int)Math.Min(count, _left);
            _left -= read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
