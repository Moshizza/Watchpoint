using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal;
using Watchpoint.Files.Internal.Blobs;
using Watchpoint.Files.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Time;
using Xunit;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Files.Tests;

internal sealed class FilesHarness : IDisposable
{
    public const string Plan = "test.plan";
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public FilesHarness(long? quota = null)
    {
        Directory = System.IO.Directory.CreateTempSubdirectory("wp-files-").FullName;
        _connection.Open();
        Factory = new SqliteFactory(_connection, Clock);
        using (var db = Factory.CreateDbContext())
        {
            db.Database.EnsureCreated();
        }

        Categories.Register(new FileCategory(Plan, "test", 1000,
            new HashSet<string> { "image/png", "image/jpeg", "image/svg+xml", "application/pdf", "text/csv", "application/json" },
            QuotaBytes: quota));
        Store = Create(Node);
    }

    public string Directory { get; }

    public NodeId Node { get; } = NodeId.New();

    public TestClock Clock { get; } = new();

    public FakeDisk Disk { get; } = new();

    public FakeReplicator Replicator { get; } = new();

    public FileCategories Categories { get; } = new();

    public IDbContextFactory<FilesDbContext> Factory { get; }

    public FileStore Store { get; }

    public FileStore Create(NodeId node, string? directory = null)
    {
        var settings = new FilesSettings(directory ?? Directory, node, 100, new Dictionary<string, long>());
        return new FileStore(Factory, new LocalBlobStore(settings.Directory, Disk, settings.MinFreeBytes), Categories, Replicator,
            settings, Clock, NullLogger<FileStore>.Instance);
    }

    public static byte[] Png(int length = 40, byte fill = 1)
    {
        var bytes = new byte[length];
        Array.Fill(bytes, fill);
        ((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]).CopyTo(bytes);
        return bytes;
    }

    public static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static NewFile NewPng(string name = "plan.png", string category = Plan) => new(name, "image/png", category, UserId.New(), null);

    public async Task<FileInfo> PutAsync(byte[] bytes, NewFile? file = null)
    {
        var result = await Store.PutAsync(file ?? NewPng(), new MemoryStream(bytes), TestContext.Current.CancellationToken);
        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value);
        return result.Value;
    }

    public string BlobPath(string sha) => Path.Combine(Directory, "blobs", sha[..2], sha[2..4], sha);

    public string[] TempFiles()
    {
        var tmp = Path.Combine(Directory, "tmp");
        return System.IO.Directory.Exists(tmp) ? System.IO.Directory.GetFiles(tmp) : [];
    }

    public void Dispose()
    {
        _connection.Dispose();
        System.IO.Directory.Delete(Directory, recursive: true);
    }

    private sealed class SqliteFactory(SqliteConnection connection, TimeProvider clock) : IDbContextFactory<FilesDbContext>
    {
        public FilesDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder().UseSqlite(connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options,
                new StorageContextInfo(FilesDbContext.ModuleName, StorageNaming.TablePrefixes, clock));
    }
}

internal sealed class FakeDisk : IDiskSpace
{
    public long Free { get; set; } = 1_000_000;

    public long AvailableBytes(string path) => Free;
}

internal sealed class FakeReplicator : IFileReplicator
{
    public List<string> Stored { get; } = [];

    public Dictionary<string, byte[]> Peers { get; } = [];

    public ValueTask OnStoredAsync(FileInfo file, CancellationToken ct)
    {
        Stored.Add(file.Sha256);
        return ValueTask.CompletedTask;
    }

    public ValueTask<Stream?> FetchMissingAsync(string sha256, CancellationToken ct) =>
        ValueTask.FromResult<Stream?>(Peers.TryGetValue(sha256, out var bytes) ? new MemoryStream(bytes) : null);
}

/// <summary>A stream that cannot seek and can fail after some bytes: a request body.</summary>
internal sealed class BodyStream(byte[] bytes, int? failAfter = null) : Stream
{
    private int _position;

    public int BytesRead => _position;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (failAfter is { } limit && _position >= limit)
        {
            throw new IOException("connection reset");
        }

        var n = Math.Min(Math.Min(count, 7), bytes.Length - _position);
        Array.Copy(bytes, _position, buffer, offset, n);
        _position += n;
        return n;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
