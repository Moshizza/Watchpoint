using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Commands.Contracts;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Storage.Contracts;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Exports;
using Watchpoint.Video.Internal.Storage;
using Watchpoint.Video.Internal.Streams;
using Xunit;

namespace Watchpoint.Video.Tests;

/// <summary>Exports on a scripted system and a database in a file. A second node is a second worker on the same database.</summary>
internal sealed class ExportHarness : IDbContextFactory<VideoDbContext>, IAsyncDisposable
{
    public const string Password = "open film";
    public static readonly DateTimeOffset Now = ScriptedVideoProvider.T0;
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"wp-exports-{Guid.NewGuid():N}.db");
    private readonly List<ExportWorker> _workers = [];

    public ExportHarness()
    {
        using (var db = CreateDbContext())
        {
            db.Database.EnsureCreated();
        }

        Files.Time = Time;
        Vault.Time = Time;
        Rights = new VideoRights(Grants, Time);
        Store = new ExportStore(this);
        Passwords = new ExportPasswords(Vault, Store, Time);
        Trail = new ExportAudit(Audit, new FakeNames(), Cameras);
        Service = new ExportService(Rights, Cameras, Proofs, Store, Passwords, Changes, Trail, new FakeNames(), Settings, Time);
        Worker = NewWorker();
    }

    public FakeTimeProvider Time { get; } = new(Now);

    public FakeGrants Grants { get; } = new();

    public FakeCameras Cameras { get; } = new();

    public FakeAudit Audit { get; } = new();

    public FakePictureFiles Files { get; } = new();

    public FakeVault Vault { get; } = new();

    public FakeProofs Proofs { get; } = new();

    public VideoSettings Settings { get; } = new();

    public VideoRights Rights { get; }

    public ExportStore Store { get; }

    public ExportPasswords Passwords { get; }

    public ExportChanges Changes { get; } = new();

    public ExportAudit Trail { get; }

    public ExportService Service { get; }

    public ExportWorker Worker { get; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static ExportRequest Request(string? password = null, string? reason = null, string? proof = null) =>
        new([VideoHarness.Camera.Value], Now.AddHours(-1), Now.AddMinutes(-50), "video/mp4", password, reason, proof);

    public ExportWorker NewWorker(IWorkOwnership? ownership = null)
    {
        var worker = new ExportWorker(Store, Passwords, Changes, Trail, Rights, Cameras, ownership ?? new SingleNodeWorkOwnership(), Files, Settings, Time, NullLogger<ExportWorker>.Instance);
        _workers.Add(worker);
        return worker;
    }

    /// <summary>Asks for an export; the next one comes later, so their order is known.</summary>
    public async Task<Result<ExportRecord>> AskAsync(ExportRequest? request = null, VideoRequester? who = null)
    {
        var asked = await Service.RequestAsync(request ?? Request(), who ?? VideoHarness.Alice, Ct);
        Time.Advance(TimeSpan.FromMilliseconds(1));
        return asked;
    }

    public async Task<ExportRecord> RowAsync(ExportRecord export) => (await Store.FindAsync(export.Id, Ct)).ShouldNotBeNull();

    /// <summary>Lets time pass, round after round, until an export is where it should be.</summary>
    public async Task<ExportRecord> UntilAsync(ExportRecord export, Func<ExportRecord, bool> there, ExportWorker? worker = null)
    {
        for (var round = 0; round < 500; round++)
        {
            await (worker ?? Worker).RoundAsync(Ct);
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, Ct);
            if (await RowAsync(export) is var row && there(row))
            {
                return row;
            }

            Time.Advance(ExportWorker.Every);
        }

        throw new ShouldAssertException($"The export is {(await RowAsync(export)).State} ({(await RowAsync(export)).Error}).");
    }

    public Task<ExportRecord> UntilAsync(ExportRecord export, CameraExportState state, ExportWorker? worker = null) => UntilAsync(export, e => e.State == state, worker);

    public async Task<IReadOnlyList<ExportRecord>> ListAsync(VideoRequester? who = null) => (await Service.ListAsync(who ?? VideoHarness.Alice, new PageRequest(), Ct)).Value.Items;

    public VideoDbContext CreateDbContext() => new(new DbContextOptionsBuilder().UseSqlite($"Data Source={_file};Pooling=False").UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options,
        new StorageContextInfo(VideoDbContext.ModuleName, StorageNaming.TablePrefixes, TimeProvider.System));

    public async ValueTask DisposeAsync()
    {
        foreach (var worker in _workers)
        {
            await worker.DisposeAsync();
        }

        Changes.Dispose();
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }
}

/// <summary>One proof, good once.</summary>
internal sealed class FakeProofs : IStepUpProofs
{
    public string? Good { get; set; }

    public Result Consume(string? token, SessionId session, DateTimeOffset now)
    {
        if (token is null || token != Good)
        {
            return Error.Forbidden("identity.stepup.required");
        }

        Good = null;
        return Result.Success();
    }
}

/// <summary>The secrets, in memory.</summary>
internal sealed class FakeVault : ISecretVault
{
    public TimeProvider Time { get; set; } = TimeProvider.System;

    public ConcurrentDictionary<SecretId, (string Name, SecretOwner Owner, byte[] Value, DateTimeOffset At)> All { get; } = new();

    public Task<Result<SecretId>> CreateAsync(string name, SecretKind kind, SecretOwner owner, ReadOnlyMemory<byte> value, DateTimeOffset? expiresAt, CancellationToken ct)
    {
        var id = SecretId.New();
        All[id] = (name, owner, value.ToArray(), Time.GetUtcNow());
        return Task.FromResult(Result.Success(id));
    }

    public Task<Result<SecretValue>> ReadAsync(SecretId id, SecretOwner caller, string purpose, CancellationToken ct) =>
        Task.FromResult(All.TryGetValue(id, out var secret) && secret.Owner == caller ? Result.Success(SecretValue.Copy(secret.Value)) : Error.NotFound("secrets.secret.not_found"));

    public Task<Result> DeleteAsync(SecretId id, SecretOwner caller, CancellationToken ct)
    {
        All.TryRemove(id, out _);
        return Task.FromResult(Result.Success());
    }

    public Task<Result> ReplaceAsync(SecretId id, SecretOwner caller, ReadOnlyMemory<byte> value, DateTimeOffset? expiresAt, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<SecretMetadata>> GetMetadataAsync(SecretId id, CancellationToken ct) => throw new NotSupportedException();

    public Task<IReadOnlyList<SecretMetadata>> ListAsync(SecretOwner? owner, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<SecretMetadata>>([.. All.Select(s => new SecretMetadata(s.Key, s.Value.Name, SecretKind.Password, s.Value.Owner, s.Value.At, s.Value.At, null, null, 1))]);

    public Task<Result<int>> RewrapAllAsync(CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>The connections of a node of a cluster.</summary>
internal sealed class FakeOwnership : IWorkOwnership
{
    public volatile bool Owns;

    public bool IsClustered => true;

    public event Action<WorkOwnershipChange>? Changed
    {
        add { }
        remove { }
    }

    public void DeclareConnections(IReadOnlyCollection<ConnectionId> connections) => throw new NotSupportedException();

    public void ReportFencedOut(int partition) => throw new NotSupportedException();

    public bool OwnsPartition(int partition) => false;

    public ulong? PartitionFence(int partition) => null;

    public bool OwnsConnection(ConnectionId connection) => Owns;

    public ulong? ConnectionFence(ConnectionId connection) => 1;
}
