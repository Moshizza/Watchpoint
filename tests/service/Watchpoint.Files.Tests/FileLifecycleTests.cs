using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal.Lifecycle;
using Watchpoint.Kernel.Ids;
using Xunit;
using static Watchpoint.Files.Tests.FilesHarness;

namespace Watchpoint.Files.Tests;

[Trait("layer", "U")]
[Trait("spec", "FIL")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class FileLifecycleTests : IDisposable
{
    private readonly FilesHarness _h = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task FIL_U_014_An_unreferenced_file_is_soft_deleted_after_the_grace_and_purged_after_seven_days()
    {
        var unused = await _h.PutAsync(Png(40, 1));
        var used = await _h.PutAsync(Png(40, 2));
        await _h.Store.AddAsync(new FileRef(used.Id, "syn", "plan", Guid.CreateVersion7()), Ct);

        _h.Clock.Advance(TimeSpan.FromHours(23));
        (await _h.Collector.RunAsync(Ct)).Deleted.ShouldBe(0);
        _h.Clock.Advance(TimeSpan.FromHours(2));
        (await _h.Collector.RunAsync(Ct)).Deleted.ShouldBe(1);

        (await _h.Store.GetInfoAsync(unused.Id, Ct)).Error.Code.Value.ShouldBe(FileErrors.FileNotFound);
        (await _h.Store.GetInfoAsync(used.Id, Ct)).IsSuccess.ShouldBeTrue();
        File.Exists(_h.BlobPath(unused.Sha256)).ShouldBeTrue();

        _h.Clock.Advance(TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1));
        var report = await _h.Collector.RunAsync(Ct);

        (report.Purged, report.FreedBytes).ShouldBe((1, 40));
        File.Exists(_h.BlobPath(unused.Sha256)).ShouldBeFalse();
        File.Exists(_h.BlobPath(used.Sha256)).ShouldBeTrue();
        await using var db = _h.Factory.CreateDbContext();
        (await db.Files.CountAsync(Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task FIL_U_014_A_shared_blob_is_kept_and_the_grace_starts_again_when_a_reference_goes()
    {
        var first = await _h.PutAsync(Png());
        var second = await _h.PutAsync(Png());
        var entity = Guid.CreateVersion7();
        await _h.Store.AddAsync(new FileRef(second.Id, "syn", "plan", entity), Ct);

        _h.Clock.Advance(TimeSpan.FromDays(2));
        await _h.Collector.RunAsync(Ct);
        _h.Clock.Advance(TimeSpan.FromDays(8));
        await _h.Collector.RunAsync(Ct);
        (await _h.Store.GetInfoAsync(first.Id, Ct)).IsSuccess.ShouldBeFalse();
        File.Exists(_h.BlobPath(first.Sha256)).ShouldBeTrue();

        // Stored long ago, released now: not collected at once.
        await _h.Store.ReplaceForEntityAsync("syn", "plan", entity, [], null, null, Ct);
        (await _h.Collector.RunAsync(Ct)).Deleted.ShouldBe(0);
        _h.Clock.Advance(TimeSpan.FromHours(25));
        (await _h.Collector.RunAsync(Ct)).Deleted.ShouldBe(1);
    }

    [Fact]
    public async Task FIL_U_014_A_blob_without_a_row_goes_after_the_grace_and_one_with_a_row_stays()
    {
        var file = await _h.PutAsync(Png(40, 1));
        await _h.Store.AddAsync(new FileRef(file.Id, "a", "b", Guid.CreateVersion7()), Ct);
        var orphan = Png(40, 7);
        Directory.CreateDirectory(Path.GetDirectoryName(_h.BlobPath(Hash(orphan)))!);
        await File.WriteAllBytesAsync(_h.BlobPath(Hash(orphan)), orphan, Ct);
        _h.Age(Hash(orphan));
        _h.Age(file.Sha256);

        (await _h.Collector.RunAsync(Ct)).Purged.ShouldBe(0);
        _h.Clock.Advance(TimeSpan.FromHours(25));
        (await _h.Collector.RunAsync(Ct)).Purged.ShouldBe(1);

        File.Exists(_h.BlobPath(Hash(orphan))).ShouldBeFalse();
        File.Exists(_h.BlobPath(file.Sha256)).ShouldBeTrue();
    }

    [Fact]
    public async Task FIL_U_014_Another_node_marks_but_does_not_purge()
    {
        var file = await _h.PutAsync(Png());
        var other = new FileGarbageCollector(_h.Factory, new Internal.Blobs.LocalBlobStore(Path.Combine(_h.Directory, "other"), _h.Disk, 0),
            new Internal.FilesSettings(Path.Combine(_h.Directory, "other"), NodeId.New(), 0, new Dictionary<string, long>()), _h.Clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FileGarbageCollector>.Instance);

        _h.Clock.Advance(TimeSpan.FromDays(2));
        (await other.RunAsync(Ct)).Deleted.ShouldBe(1);
        _h.Clock.Advance(TimeSpan.FromDays(8));
        (await other.RunAsync(Ct)).Purged.ShouldBe(0);

        File.Exists(_h.BlobPath(file.Sha256)).ShouldBeTrue();
        (await _h.Collector.RunAsync(Ct)).Purged.ShouldBe(1);
        File.Exists(_h.BlobPath(file.Sha256)).ShouldBeFalse();
    }

    [Fact]
    public async Task FIL_U_014_Delete_is_refused_while_referenced()
    {
        var file = await _h.PutAsync(Png());
        var reference = new FileRef(file.Id, "a", "b", Guid.CreateVersion7());
        await _h.Store.AddAsync(reference, Ct);

        (await _h.Store.DeleteAsync(file.Id, "test", Ct)).Error.Code.Value.ShouldBe(FileErrors.FileReferenced);
        await _h.Store.RemoveAsync(reference, Ct);
        (await _h.Store.DeleteAsync(file.Id, "test", Ct)).IsSuccess.ShouldBeTrue();

        (await _h.Store.OpenAsync(file.Id, null, Ct)).Error.Code.Value.ShouldBe(FileErrors.FileNotFound);
        (await _h.Store.DeleteAsync(file.Id, "test", Ct)).Error.Code.Value.ShouldBe(FileErrors.FileNotFound);
        (await _h.Store.AddAsync(reference, Ct)).Error.Code.Value.ShouldBe(FileErrors.FileNotFound);
    }

    [Fact]
    public async Task FIL_U_015_Retention_removes_a_file_even_when_referenced()
    {
        var file = await _h.PutAsync(Png(), NewPng(category: Kept));
        await _h.Store.AddAsync(new FileRef(file.Id, "alm", "alarm", Guid.CreateVersion7()), Ct);

        _h.Clock.Advance(TimeSpan.FromDays(29));
        (await _h.Collector.RunAsync(Ct)).Deleted.ShouldBe(0);
        _h.Clock.Advance(TimeSpan.FromDays(2));
        (await _h.Collector.RunAsync(Ct)).Deleted.ShouldBe(1);

        (await _h.Store.GetInfoAsync(file.Id, Ct)).Error.Code.Value.ShouldBe(FileErrors.FileNotFound);
        _h.Clock.Advance(TimeSpan.FromDays(8));
        await _h.Collector.RunAsync(Ct);
        (await _h.Store.GetAsync(file.Id, Ct)).ShouldBeEmpty();
        File.Exists(_h.BlobPath(file.Sha256)).ShouldBeFalse();
    }

    [Fact]
    public async Task FIL_U_018_A_tampered_blob_quarantines_its_files_and_counts_for_health()
    {
        var file = await _h.PutAsync(Png());
        await _h.Store.AddAsync(new FileRef(file.Id, "a", "b", Guid.CreateVersion7()), Ct);
        (await _h.Integrity.RunAsync(Ct)).ShouldBe(0);

        await File.WriteAllBytesAsync(_h.BlobPath(file.Sha256), Png(40, 9), Ct);
        (await _h.Integrity.RunAsync(Ct)).ShouldBe(1);

        (await _h.Store.GetInfoAsync(file.Id, Ct)).Value.State.ShouldBe(FileState.Quarantined);
        (await _h.Store.OpenAsync(file.Id, null, Ct)).Error.Code.Value.ShouldBe(FileErrors.FileNotFound);
        var statistics = await _h.Store.SampleAsync(Ct);
        statistics.IntegrityIssues.ShouldBe(1);

        // The damaged content is kept for whoever looks into it.
        _h.Clock.Advance(TimeSpan.FromDays(30));
        await _h.Collector.RunAsync(Ct);
        File.Exists(_h.BlobPath(file.Sha256)).ShouldBeTrue();
    }

    [Fact]
    public async Task FIL_U_018_A_good_copy_from_a_peer_repairs_the_blob()
    {
        var bytes = Png();
        var file = await _h.PutAsync(bytes);
        await File.WriteAllBytesAsync(_h.BlobPath(file.Sha256), Png(40, 9), Ct);
        _h.Replicator.Peers[file.Sha256] = bytes;

        (await _h.Integrity.RunAsync(Ct)).ShouldBe(0);

        (await File.ReadAllBytesAsync(_h.BlobPath(file.Sha256), Ct)).ShouldBe(bytes);
        (await _h.Store.GetInfoAsync(file.Id, Ct)).Value.State.ShouldBe(FileState.Available);
    }
}
