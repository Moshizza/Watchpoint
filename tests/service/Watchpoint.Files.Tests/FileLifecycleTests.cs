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
    public async Task FIL_U_014_A_blob_without_a_row_goes_seven_days_after_it_was_found_and_one_with_a_row_stays()
    {
        var file = await _h.PutAsync(Png(40, 1));
        await _h.Store.AddAsync(new FileRef(file.Id, "a", "b", Guid.CreateVersion7()), Ct);
        var orphan = Png(40, 7);
        Directory.CreateDirectory(Path.GetDirectoryName(_h.BlobPath(Hash(orphan)))!);
        await File.WriteAllBytesAsync(_h.BlobPath(Hash(orphan)), orphan, Ct);

        // Its own age does not count: a disk can be older than a restored database.
        File.SetLastWriteTimeUtc(_h.BlobPath(Hash(orphan)), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        (await _h.Collector.RunAsync(Ct)).Purged.ShouldBe(0);
        var found = await _h.Store.SampleAsync(Ct);
        (found.Unknown, found.UnknownUntil).ShouldBe((1, _h.Clock.GetUtcNow() + TimeSpan.FromDays(7)));
        _h.Clock.Advance(TimeSpan.FromDays(6));
        (await _h.Collector.RunAsync(Ct)).Purged.ShouldBe(0);
        _h.Clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(1));
        (await _h.Collector.RunAsync(Ct)).Purged.ShouldBe(1);

        File.Exists(_h.BlobPath(Hash(orphan))).ShouldBeFalse();
        File.Exists(_h.BlobPath(file.Sha256)).ShouldBeTrue();
        (await _h.Store.SampleAsync(Ct)).Unknown.ShouldBe(0);
    }

    [Fact]
    public async Task FIL_U_041_Unknown_content_that_gets_a_file_or_was_taken_away_is_forgotten_and_counts_anew()
    {
        var bytes = Png(40, 7);
        var path = _h.BlobPath(Hash(bytes));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, bytes, Ct);
        await _h.Collector.RunAsync(Ct);
        _h.Clock.Advance(TimeSpan.FromDays(5));

        var file = await _h.PutAsync(bytes);
        (await _h.Store.SampleAsync(Ct)).Unknown.ShouldBe(0);
        await using (var db = _h.Factory.CreateDbContext())
        {
            // The database of before the upload is back.
            await db.Files.Where(f => f.Id == file.Id.Value).ExecuteDeleteAsync(Ct);
        }

        await _h.Collector.RunAsync(Ct);
        _h.Clock.Advance(TimeSpan.FromDays(6));
        (await _h.Collector.RunAsync(Ct)).Purged.ShouldBe(0);
        File.Exists(path).ShouldBeTrue("seven days from the second time it was found");

        File.Delete(path);
        await _h.Collector.RunAsync(Ct);
        (await _h.Store.SampleAsync(Ct)).Unknown.ShouldBe(0);
        await File.WriteAllBytesAsync(path, bytes, Ct);
        _h.Clock.Advance(TimeSpan.FromDays(6));
        (await _h.Collector.RunAsync(Ct)).Purged.ShouldBe(0);
        File.Exists(path).ShouldBeTrue();
    }

    [Fact]
    public async Task FIL_U_014_Another_node_purges_the_file_and_leaves_an_order_for_the_content()
    {
        var file = await _h.PutAsync(Png());
        var other = _h.CreateCollector(NodeId.New(), Path.Combine(_h.Directory, "other"));

        _h.Clock.Advance(TimeSpan.FromDays(2));
        (await other.RunAsync(Ct)).Deleted.ShouldBe(1);
        _h.Clock.Advance(TimeSpan.FromDays(8));
        (await other.RunAsync(Ct)).ShouldBe(new GcReport(0, 1, 0));

        File.Exists(_h.BlobPath(file.Sha256)).ShouldBeTrue();
        (await _h.Collector.RunAsync(Ct)).ShouldBe(new GcReport(0, 0, 40));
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

    [Fact]
    public async Task FIL_U_014_A_database_that_is_not_this_directorys_removes_nothing_until_adopted()
    {
        var file = await _h.PutAsync(Png());
        await using (var db = _h.Factory.CreateDbContext())
        {
            // A fresh or wrong database: no rows, no identity.
            await db.Files.ExecuteDeleteAsync(Ct);
            await db.Stores.ExecuteDeleteAsync(Ct);
        }

        _h.Clock.Advance(TimeSpan.FromDays(30));
        (await _h.Collector.RunAsync(Ct)).Purged.ShouldBe(0);
        (await _h.Integrity.RunAsync(Ct)).ShouldBe(0);

        File.Exists(_h.BlobPath(file.Sha256)).ShouldBeTrue();
        _h.Status.Problem.ShouldBe(FileStoreStatus.NotThisDatabase);

        // The operator says it is meant: the value the log names.
        var value = _h.Status.AdoptValue!;
        (await _h.Identity(_h.Node, adopt: "something else").CheckAsync(Ct)).ShouldBeFalse();
        (await _h.Identity(_h.Node, adopt: value).CheckAsync(Ct)).ShouldBeTrue();
        _h.Status.Problem.ShouldBeNull();
        (await _h.Collector.RunAsync(Ct)).Purged.ShouldBe(0, "found only now");
        _h.Clock.Advance(TimeSpan.FromDays(7));
        (await _h.Collector.RunAsync(Ct)).Purged.ShouldBe(1);

        // A setting left behind adopts nothing a second time.
        await _h.PutAsync(Png(40, 2));
        await using (var db = _h.Factory.CreateDbContext())
        {
            await db.Stores.ExecuteDeleteAsync(Ct);
        }

        (await _h.Identity(_h.Node, adopt: value).CheckAsync(Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task FIL_U_018_A_directory_that_is_not_there_quarantines_nothing()
    {
        var file = await _h.PutAsync(Png());
        Directory.Move(Path.Combine(_h.Directory, "blobs"), Path.Combine(_h.Directory, "gone"));
        File.Delete(Path.Combine(_h.Directory, "store-id"));

        (await _h.Integrity.RunAsync(Ct)).ShouldBe(0);
        (await _h.Collector.RunAsync(Ct)).Deleted.ShouldBe(0);

        (await _h.Store.GetInfoAsync(file.Id, Ct)).Value.State.ShouldBe(FileState.Available);
        _h.Status.Problem.ShouldBe(FileStoreStatus.NotThisDatabase);
        (await _h.Store.SampleAsync(Ct)).Problem.ShouldBe(FileStoreStatus.NotThisDatabase);
    }

    [Fact]
    public async Task FIL_U_014_A_sweep_that_would_take_a_large_part_stops()
    {
        for (var i = 0; i < 1001; i++)
        {
            var sha = i.ToString("x64", System.Globalization.CultureInfo.InvariantCulture);
            Directory.CreateDirectory(Path.GetDirectoryName(_h.BlobPath(sha))!);
            await File.WriteAllBytesAsync(_h.BlobPath(sha), [1], Ct);
        }

        (await _h.Collector.RunAsync(Ct)).Purged.ShouldBe(0);
        (_h.Status.Problem, (await _h.Store.SampleAsync(Ct)).Unknown).ShouldBe((null, 1001));
        _h.Clock.Advance(TimeSpan.FromDays(8));

        (await _h.Collector.RunAsync(Ct)).Purged.ShouldBe(0);

        Directory.GetFiles(Path.Combine(_h.Directory, "blobs"), "*", SearchOption.AllDirectories).Length.ShouldBe(1001);
        _h.Status.Problem.ShouldBe(FileStoreStatus.SweepHeld);
    }

    [Fact]
    public async Task FIL_U_018_A_missing_blob_counts_but_keeps_its_file_which_works_again_when_it_returns()
    {
        var bytes = Png();
        var file = await _h.PutAsync(bytes);
        File.Delete(_h.BlobPath(file.Sha256));

        (await _h.Integrity.RunAsync(Ct)).ShouldBe(0);

        (await _h.Store.GetInfoAsync(file.Id, Ct)).Value.State.ShouldBe(FileState.Available);
        (await _h.Store.OpenAsync(file.Id, null, Ct)).Error.Code.Value.ShouldBe(FileErrors.BlobMissing);
        (await _h.Store.SampleAsync(Ct)).IntegrityIssues.ShouldBe(1);

        await File.WriteAllBytesAsync(_h.BlobPath(file.Sha256), bytes, Ct);
        (await _h.Integrity.RunAsync(Ct)).ShouldBe(0);

        (await _h.Store.SampleAsync(Ct)).IntegrityIssues.ShouldBe(0);
        await using var content = (await _h.Store.OpenAsync(file.Id, null, Ct)).Value;
        content.Length.ShouldBe(bytes.Length);
    }

    [Fact]
    public async Task FIL_U_018_A_hash_is_read_twice_before_a_file_is_set_aside()
    {
        var file = await _h.PutAsync(Png());
        var reads = 0;
        var check = _h.Integrity;
        var open = check.Open;
        check.Open = sha => ++reads == 1 ? new MemoryStream([1, 2, 3]) : open(sha);

        (await check.RunAsync(Ct)).ShouldBe(0);

        reads.ShouldBe(2);
        (await _h.Store.GetInfoAsync(file.Id, Ct)).Value.State.ShouldBe(FileState.Available);
    }

    [Fact]
    public async Task FIL_U_014_A_pass_goes_on_until_nothing_is_due()
    {
        for (byte i = 1; i <= 5; i++)
        {
            await _h.PutAsync(Png(40, i));
        }

        _h.Clock.Advance(TimeSpan.FromDays(2));
        var collector = _h.Collector;
        collector.BatchSize = 2;

        (await collector.RunAsync(Ct)).Deleted.ShouldBe(5);
        _h.Clock.Advance(TimeSpan.FromDays(8));
        (await collector.RunAsync(Ct)).Purged.ShouldBe(5);
    }

    [Fact]
    public async Task FIL_U_018_A_blob_that_may_not_be_read_counts_and_changes_no_file()
    {
        var file = await _h.PutAsync(Png());
        var check = _h.Integrity;
        check.Open = _ => throw new UnauthorizedAccessException("rights");

        (await check.RunAsync(Ct)).ShouldBe(0);

        (await _h.Store.GetInfoAsync(file.Id, Ct)).Value.State.ShouldBe(FileState.Available);
        (await _h.Store.SampleAsync(Ct)).IntegrityIssues.ShouldBe(1);
    }

    [Fact]
    public async Task FIL_U_018_A_repair_that_did_not_take_is_not_reported_and_quarantines_nothing()
    {
        var bytes = Png();
        var file = await _h.PutAsync(bytes);
        _h.Replicator.Peers[file.Sha256] = bytes;
        var check = _h.Integrity;

        // As on Windows when the damaged blob is open and cannot be replaced: what is read stays wrong.
        check.Open = _ => new MemoryStream([1, 2, 3]);

        (await check.RunAsync(Ct)).ShouldBe(0);

        (await _h.Store.GetInfoAsync(file.Id, Ct)).Value.State.ShouldBe(FileState.Available);
        (await _h.Store.SampleAsync(Ct)).IntegrityIssues.ShouldBe(1);
    }
}
