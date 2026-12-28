using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal;
using Watchpoint.Files.Internal.Blobs;
using Watchpoint.Files.Internal.Copies;
using Watchpoint.Files.Internal.Lifecycle;
using Watchpoint.Files.Internal.Validation;
using Watchpoint.Kernel.Ids;
using Watchpoint.Testing.Time;
using Xunit;
using static Watchpoint.Files.Tests.FilesHarness;

namespace Watchpoint.Files.Tests;

/// <summary>Every node of a cluster gets a copy of every file (spec FIL §8, CLU §10).</summary>
[Trait("layer", "U")]
[Trait("spec", "FIL")]
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class FileCopyTests : IDisposable
{
    private readonly FilesHarness _h = new();
    private readonly Way _way = new();
    private readonly Node _a;
    private readonly Node _b;

    public FileCopyTests()
    {
        _a = new Node(_h, _way, "a");
        _b = new Node(_h, _way, "b");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task CLU_U_079_A_file_stored_on_one_node_gets_to_the_other_and_nothing_stays_on_the_way()
    {
        var bytes = Png(200, 7);
        var file = await _a.PutAsync(bytes);
        await _b.Copies.StepAsync(Ct);
        (await _b.Copies.CountMissingAsync(Ct)).ShouldBe(1);

        await SettleAsync(_a, _b);

        (await File.ReadAllBytesAsync(_b.PathOf(file), Ct)).ShouldBe(bytes);
        await using var content = (await _b.Store.OpenAsync(file.Id, null, Ct)).Value;
        content.Stream.Length.ShouldBe(bytes.Length);
        _way.Objects.ShouldBeEmpty();
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await SettleAsync(_a, _b);
        (await _b.Copies.CountMissingAsync(Ct)).ShouldBe(0);
        (await _a.Copies.StepAsync(Ct) || await _b.Copies.StepAsync(Ct)).ShouldBeFalse("there is nothing left to do");
    }

    [Fact]
    public async Task FIL_U_028_What_arrives_damaged_or_half_is_not_kept_and_is_sent_again()
    {
        var file = await _a.PutAsync(Png(200, 7));
        var good = await File.ReadAllBytesAsync(_a.PathOf(file), Ct);
        foreach (var damaged in new[] { Png(200, 8), good[..150], [.. good, 1] })
        {
            await _b.Copies.StepAsync(Ct);
            _way.Objects[file.Sha256] = damaged;

            await _b.Copies.StepAsync(Ct);

            File.Exists(_b.PathOf(file)).ShouldBeFalse();
            _b.TempFiles().ShouldBeEmpty();
            _way.Objects.ShouldBeEmpty("it is taken away, so that it is sent again");
        }

        _way.CutAfter = 50;
        await _a.Copies.StepAsync(Ct);
        await _b.Copies.StepAsync(Ct);
        File.Exists(_b.PathOf(file)).ShouldBeFalse();
        _b.TempFiles().ShouldBeEmpty();

        _way.CutAfter = null;
        await SettleAsync(_a, _b);
        (await File.ReadAllBytesAsync(_b.PathOf(file), Ct)).ShouldBe(good);
    }

    [Fact]
    public async Task FIL_U_029_Only_files_that_were_checked_and_are_in_use_are_copied()
    {
        _h.Categories.Register(new FileCategory("test.local", "test", 1000, new HashSet<string> { "image/png" }, Replicated: false));
        var deleted = await _a.PutAsync(Png(100, 1));
        var quarantined = await _a.PutAsync(Png(100, 2));
        var failed = await _a.PutAsync(Png(100, 3));
        var large = await _a.PutAsync(Png(100, 4));
        var local = await _a.PutAsync(Png(100, 5), "test.local");
        var good = await _a.PutAsync(Png(100, 6));

        // The same content is good in one file and set aside in another.
        var both = await _a.PutAsync(Png(100, 7));
        var twin = await _a.PutAsync(Png(100, 7));
        await using (var db = await _h.Factory.CreateDbContextAsync(Ct))
        {
            await db.Files.Where(f => f.Id == deleted.Id.Value).ExecuteUpdateAsync(s => s.SetProperty(f => f.State, (short)FileState.Deleted), Ct);
            await db.Files.Where(f => f.Id == quarantined.Id.Value || f.Id == twin.Id.Value)
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.State, (short)FileState.Quarantined), Ct);
            await db.Files.Where(f => f.Id == failed.Id.Value).ExecuteUpdateAsync(s => s.SetProperty(f => f.IntegrityFailed, true), Ct);
            await db.Files.Where(f => f.Id == large.Id.Value).ExecuteUpdateAsync(s => s.SetProperty(f => f.Size, FileCopies.MaxFileBytes + 1), Ct);
        }

        await SettleAsync(_a, _b);

        _way.Sent.ShouldBe([good.Sha256]);
        File.Exists(_b.PathOf(good)).ShouldBeTrue();
        foreach (var file in new[] { deleted, quarantined, failed, large, local, both })
        {
            File.Exists(_b.PathOf(file)).ShouldBeFalse();
        }
    }

    [Fact]
    public async Task FIL_U_030_A_node_with_a_full_disk_takes_no_copy_says_so_and_goes_on_when_there_is_room()
    {
        var file = await _a.PutAsync(Png(200, 7));
        _b.Disk.Free = 250;

        await SettleAsync(_a, _b);

        _way.Sent.ShouldBeEmpty("nobody sends what it has no room for");
        (_b.Status.CopyProblem, _a.Status.CopyProblem).ShouldBe((FileStoreStatus.CopiesDiskFull, null));

        // The disk fills up while the content is on the way.
        _b.Disk.Free = 1000;
        await _b.Copies.StepAsync(Ct);
        await _a.Copies.StepAsync(Ct);
        _way.Objects.ShouldHaveSingleItem();
        _way.Opened = () => _b.Disk.Free = 250;
        await _b.Copies.StepAsync(Ct);
        _way.Opened = null;
        _b.Status.CopyProblem.ShouldBe(FileStoreStatus.CopiesDiskFull);
        File.Exists(_b.PathOf(file)).ShouldBeFalse();
        _b.TempFiles().ShouldBeEmpty();
        await SettleAsync(_a, _b);
        _way.Objects.ShouldBeEmpty("nobody asks for it now");

        _b.Disk.Free = 1000;
        await SettleAsync(_a, _b);
        _b.Status.CopyProblem.ShouldBeNull();
        File.Exists(_b.PathOf(file)).ShouldBeTrue();
    }

    [Fact]
    public async Task FIL_U_031_What_somebody_reads_goes_first_then_new_files_before_old_ones_within_the_limit()
    {
        List<Watchpoint.Files.Contracts.FileInfo> files = [];
        for (byte i = 0; i < 4; i++)
        {
            files.Add(await _a.PutAsync(Png(200, i)));
            _h.Clock.Advance(TimeSpan.FromMinutes(1));
        }

        _way.Capacity = 250;
        await _b.Copies.StepAsync(Ct);
        var reading = _b.Copies.FetchMissingAsync(files[0].Sha256, Ct).AsTask();
        var most = 0;
        for (var i = 0; i < 10; i++)
        {
            await _a.Copies.StepAsync(Ct);
            most = Math.Max(most, _way.Objects.Count);
            await _b.Copies.StepAsync(Ct);
        }

        await reading;
        most.ShouldBe(1);
        _way.Sent.ShouldBe([files[0].Sha256, files[3].Sha256, files[2].Sha256, files[1].Sha256]);
    }

    [Fact]
    public async Task FIL_U_032_A_node_whose_own_content_is_lost_or_damaged_gets_it_back_from_another()
    {
        var lost = await _a.PutAsync(Png(200, 1));
        var damaged = await _a.PutAsync(Png(200, 2));
        await SettleAsync(_a, _b);
        File.Delete(_a.PathOf(lost));
        await File.WriteAllBytesAsync(_a.PathOf(damaged), Png(200, 3), Ct);
        _way.Sent.Clear();
        var c = new Node(_h, _way, "c");

        // Whose turn it is changes with time: both of those that have it are asked.
        for (var i = 0; i < 4; i++)
        {
            await SettleAsync(_a, _b, c);
            _h.Clock.Advance(TimeSpan.FromMinutes(1));
        }

        foreach (var node in new[] { c, _b })
        {
            (await File.ReadAllBytesAsync(node.PathOf(lost), Ct)).ShouldBe(Png(200, 1));
            (await File.ReadAllBytesAsync(node.PathOf(damaged), Ct)).ShouldBe(Png(200, 2));
        }

        (await _a.Copies.FetchMissingAsync(lost.Sha256, Ct).AsTask().WhileAsync(() => SettleAsync(_a, _b, c))).ShouldBeNull("it is in its place already");
        await _a.Copies.FetchMissingAsync(damaged.Sha256, Ct).AsTask().WhileAsync(() => SettleAsync(_a, _b, c));
        (await File.ReadAllBytesAsync(_a.PathOf(lost), Ct)).ShouldBe(Png(200, 1));
        (await File.ReadAllBytesAsync(_a.PathOf(damaged), Ct)).ShouldBe(Png(200, 2));
    }

    [Fact]
    public async Task FIL_U_033_Copies_are_read_no_faster_than_the_limit()
    {
        var clock = new TestClock();
        await using var stream = new CopyStream(new MemoryStream(new byte[3000]), new CopyRate(1000, clock));
        for (var second = 1; second <= 3; second++)
        {
            var reading = stream.ReadExactlyAsync(new byte[1000], Ct).AsTask();
            await clock.WaitForTimersAsync(second, Ct);
            clock.Advance(TimeSpan.FromMilliseconds(999));
            reading.IsCompleted.ShouldBeFalse();
            clock.Advance(TimeSpan.FromMilliseconds(1));
            await reading;
        }
    }

    [Fact]
    public async Task FIL_U_034_What_a_node_has_from_before_counts_once_it_was_read_and_another_directory_is_looked_at_anew()
    {
        var good = await _a.PutAsync(Png(200, 1));
        var bad = await _a.PutAsync(Png(200, 2));
        await using (var db = await _h.Factory.CreateDbContextAsync(Ct))
        {
            // As the update of an older version finds it.
            await db.Blobs.ExecuteUpdateAsync(s => s.SetProperty(b => b.StoredAt, (DateTimeOffset?)null), Ct);
        }

        await File.WriteAllBytesAsync(_a.PathOf(bad), Png(200, 3), Ct);
        await SettleAsync(_a, _b);

        File.Exists(_b.PathOf(good)).ShouldBeTrue();
        File.Exists(_b.PathOf(bad)).ShouldBeFalse();
        _way.Sent.ShouldBe([good.Sha256]);

        // The right content is put back by hand: found after some minutes, without a restart.
        await File.WriteAllBytesAsync(_a.PathOf(bad), Png(200, 2), Ct);
        await SettleAsync(_a, _b);
        File.Exists(_b.PathOf(bad)).ShouldBeFalse();
        _h.Clock.Advance(FileCopies.LookAllAfter);
        await SettleAsync(_a, _b);
        File.Exists(_b.PathOf(bad)).ShouldBeTrue();

        // The disk of the second node is replaced by an empty one.
        Directory.Delete(_b.Directory, recursive: true);
        await SettleAsync(_a, _b);
        File.Exists(_b.PathOf(good)).ShouldBeTrue();
    }

    [Fact]
    public async Task FIL_U_035_Reading_waits_for_what_another_node_has_and_not_for_what_none_has()
    {
        var file = await _a.PutAsync(Png(200, 1));
        await using (var content = (await _b.Store.OpenAsync(file.Id, null, Ct).WhileAsync(() => SettleAsync(_a, _b))).Value)
        {
            content.Stream.Length.ShouldBe(200);
        }

        var second = await _a.PutAsync(Png(200, 2));
        _way.Running.Remove(_a.Id);
        (await _b.Store.OpenAsync(second.Id, null, Ct)).Error.Code.Value.ShouldBe(FileErrors.BlobElsewhere, "without waiting: the clock stands still");
        (await _b.Store.OpenAsync(file.Id, null, Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task FIL_U_036_A_file_deleted_while_it_is_on_the_way_gets_no_copy()
    {
        var file = await _a.PutAsync(Png(200, 1));
        await _b.Copies.StepAsync(Ct);
        await _a.Copies.StepAsync(Ct);
        _way.Opened = () =>
        {
            using var db = _h.Factory.CreateDbContext();
            db.Files.Where(f => f.Id == file.Id.Value).ExecuteUpdate(s => s.SetProperty(f => f.State, (short)FileState.Deleted));
        };

        await SettleAsync(_a, _b);

        File.Exists(_b.PathOf(file)).ShouldBeFalse();
        _b.TempFiles().ShouldBeEmpty();
        _way.Objects.ShouldBeEmpty();
    }

    [Fact]
    public async Task FIL_U_037_Nodes_that_cannot_reach_each_other_say_so_after_some_minutes_and_lose_nothing()
    {
        var file = await _a.PutAsync(Png(200, 1));
        _way.Reachable = false;
        await SettleAsync(_a, _b);
        _b.Status.CopyProblem.ShouldBeNull();

        _h.Clock.Advance(FileCopies.SilenceAllowed);
        await SettleAsync(_a, _b);
        _b.Status.CopyProblem.ShouldBe(FileStoreStatus.CopiesUnreachable);

        _way.Reachable = true;
        await SettleAsync(_a, _b);
        _b.Status.CopyProblem.ShouldBeNull();
        File.Exists(_b.PathOf(file)).ShouldBeTrue();
    }

    [Fact]
    public async Task FIL_U_047_While_the_others_cannot_be_reached_a_node_looks_again_soon_and_tells_them_when_it_can()
    {
        await _a.PutAsync(Png(100, 1));
        await _a.Copies.StepAsync(Ct);
        _a.Copies.Pause.ShouldBe(FileCopies.Interval);
        _way.Reachable = false;
        List<double> pauses = [];
        for (var i = 0; i < 7; i++)
        {
            await _a.Copies.StepAsync(Ct);
            pauses.Add(_a.Copies.Pause.TotalSeconds);
        }

        pauses.ShouldBe([1, 2, 4, 8, 16, 30, 30]);

        var news = 0;
        _way.News += () => news++;
        _way.Reachable = true;
        await _a.Copies.StepAsync(Ct);
        news.ShouldBe(1);
        _a.Copies.Pause.ShouldBe(FileCopies.Interval);
        await _a.Copies.StepAsync(Ct);
        news.ShouldBe(1, "only once");
    }

    [Fact]
    public async Task FIL_U_038_A_file_larger_than_the_way_comes_in_pieces_and_holds_up_no_other()
    {
        (_a.Copies.PieceBytes, _b.Copies.PieceBytes, _way.Capacity) = (100, 100, 250);
        var bytes = Png(950, 1);
        var large = await _a.PutAsync(bytes);
        await _b.Copies.StepAsync(Ct);
        await _a.Copies.StepAsync(Ct);
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        var small = await _a.PutAsync(Png(90, 2));
        for (var i = 0; i < 40 && !File.Exists(_b.PathOf(large)); i++)
        {
            await _b.Copies.StepAsync(Ct);
            await _a.Copies.StepAsync(Ct);
            _way.Objects.Values.Sum(o => o.Length).ShouldBeLessThanOrEqualTo(250);
        }

        (await File.ReadAllBytesAsync(_b.PathOf(large), Ct)).ShouldBe(bytes);
        _way.Sent.Where(s => s != small.Sha256).ShouldBe(Enumerable.Range(0, 10).Select(i => $"{large.Sha256}.{i}"), "each piece once");
        _way.Sent.IndexOf(small.Sha256).ShouldBeInRange(0, 5);
        await SettleAsync(_a, _b);
        _way.Objects.ShouldBeEmpty();
        _b.Pieces().ShouldBeEmpty();
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await SettleAsync(_a, _b);
        (await _b.Copies.CountMissingAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task CLU_U_080_A_large_file_is_copied_when_somebody_reads_it_on_another_node_and_not_before()
    {
        foreach (var node in new[] { _a, _b })
        {
            (node.Copies.PieceBytes, node.Copies.UnaskedBytes) = (100, 500);
        }

        var bytes = Png(950, 1);
        var large = await _a.PutAsync(bytes);
        await SettleAsync(_a, _b);
        _way.Sent.ShouldBeEmpty();

        // Too large for the disk: the reader hears that it is elsewhere, and the small ones go on.
        _b.Disk.Free = 900;
        var small = await _a.PutAsync(Png(200, 2));
        (await _b.Store.OpenAsync(large.Id, null, Ct)).Error.Code.Value.ShouldBe(FileErrors.BlobElsewhere);
        await SettleAsync(_a, _b);
        File.Exists(_b.PathOf(small)).ShouldBeTrue();
        _b.Status.CopyProblem.ShouldBeNull();
        _b.Disk.Free = 10_000;

        // The reader gives up after a while; the pieces come all the same, also when the node that has them is away for a time.
        _way.Sent.Clear();
        var read = _b.Copies.FetchMissingAsync(large.Sha256, Ct).AsTask();
        while (_way.Sent.Count < 3)
        {
            await _b.Copies.StepAsync(Ct);
            await _a.Copies.StepAsync(Ct);
        }

        _h.Clock.Advance(FileCopies.FetchTimeout);
        (await read).ShouldBeNull();
        _way.Running.Remove(_a.Id);
        _h.Clock.Advance(FileCopies.LookAllAfter);
        await SettleAsync(_b);
        _way.Running.Add(_a.Id);
        await SettleAsync(40, _a, _b);

        await using var content = (await _b.Store.OpenAsync(large.Id, null, Ct)).Value;
        content.Stream.Length.ShouldBe(bytes.Length);
        (await File.ReadAllBytesAsync(_b.PathOf(large), Ct)).ShouldBe(bytes);
        _way.Sent.Count(s => s.StartsWith(large.Sha256, StringComparison.Ordinal)).ShouldBeLessThanOrEqualTo(11, "nothing that came is sent again, but what was on the way");
    }

    [Fact]
    public async Task FIL_U_050_Pieces_that_are_half_lost_or_together_wrong_come_again()
    {
        (_a.Copies.PieceBytes, _b.Copies.PieceBytes) = (100, 100);
        var bytes = Png(350, 1);
        var file = await _a.PutAsync(bytes);
        await _b.Copies.StepAsync(Ct);
        await _a.Copies.StepAsync(Ct);

        // Half a piece, then a longer one.
        foreach (var wrong in new[] { bytes[..50], bytes[..101] })
        {
            _way.Objects[file.Sha256 + ".0"] = wrong;
            await _b.Copies.StepAsync(Ct);
            _way.Objects.ShouldBeEmpty("it is taken away, so that it is sent again");
            await _a.Copies.StepAsync(Ct);
        }

        // The first piece came; the disk loses it.
        await _b.Copies.StepAsync(Ct);
        await _a.Copies.StepAsync(Ct);
        _b.Pieces().ShouldHaveSingleItem();
        File.Delete(_b.Pieces().Single());
        await _b.Copies.StepAsync(Ct);
        (await WantedPieceAsync(file)).ShouldBe(0);

        // A piece of the right length with other bytes shows only at the end.
        await _a.Copies.StepAsync(Ct);
        _way.Objects[file.Sha256 + ".0"] = new byte[100];
        for (var i = 0; i < 4; i++)
        {
            await _b.Copies.StepAsync(Ct);
            File.Exists(_b.PathOf(file)).ShouldBeFalse();
            await _a.Copies.StepAsync(Ct);
        }

        _b.Pieces().ShouldBeEmpty();
        await SettleAsync(_a, _b);
        (await File.ReadAllBytesAsync(_b.PathOf(file), Ct)).ShouldBe(bytes);
        _way.Objects.ShouldBeEmpty();
    }

    [Fact]
    public async Task FIL_U_051_A_node_whose_large_content_is_damaged_finds_it_when_the_pieces_were_wrong()
    {
        var c = new Node(_h, _way, "c");
        foreach (var node in new[] { _a, _b, c })
        {
            node.Copies.PieceBytes = 100;
        }

        // Two nodes have it, one of them damaged; the third gets pieces of either.
        _way.Running.Remove(c.Id);
        var bytes = Png(950, 1);
        var file = await _a.PutAsync(bytes);
        await SettleAsync(40, _a, _b);
        var damaged = bytes.ToArray();
        damaged[^1] ^= 1;
        await File.WriteAllBytesAsync(_b.PathOf(file), damaged, Ct);
        _way.Running.Add(c.Id);

        // Only the damaged one sends, until it reads its own.
        _way.Running.Remove(_a.Id);
        await SettleAsync(60, _b, c);
        File.Exists(c.PathOf(file)).ShouldBeFalse();
        _way.Running.Add(_a.Id);
        for (var i = 0; i < 4; i++)
        {
            await SettleAsync(40, _a, _b, c);
            _h.Clock.Advance(TimeSpan.FromMinutes(1));
        }

        (await File.ReadAllBytesAsync(c.PathOf(file), Ct)).ShouldBe(bytes);
        (await File.ReadAllBytesAsync(_b.PathOf(file), Ct)).ShouldBe(bytes, "it asked for it itself");
    }

    [Fact]
    public async Task FIL_U_052_Pieces_that_nobody_asks_for_any_more_are_removed()
    {
        (_a.Copies.PieceBytes, _b.Copies.PieceBytes) = (100, 100);
        var file = await _a.PutAsync(Png(350, 1));
        await _b.Copies.StepAsync(Ct);
        await _a.Copies.StepAsync(Ct);
        await _b.Copies.StepAsync(Ct);
        await _b.Collector.RunAsync(Ct);
        _b.Pieces().ShouldHaveSingleItem("it still comes");

        await using (var db = await _h.Factory.CreateDbContextAsync(Ct))
        {
            await db.Files.Where(f => f.Id == file.Id.Value).ExecuteUpdateAsync(s => s.SetProperty(f => f.State, (short)FileState.Deleted), Ct);
        }

        _h.Clock.Advance(FileCopies.LookAllAfter);
        await SettleAsync(_a, _b);
        _way.Objects.ShouldBeEmpty();
        await _b.Collector.RunAsync(Ct);
        _b.Pieces().ShouldBeEmpty();
    }

    private async Task<int> WantedPieceAsync(Watchpoint.Files.Contracts.FileInfo file)
    {
        await using var db = await _h.Factory.CreateDbContextAsync(Ct);
        return await db.Blobs.Where(b => b.Node == _b.Id.Value && b.Sha256 == file.Sha256).Select(b => b.WantedPiece).SingleAsync(Ct);
    }

    [Fact]
    public async Task FIL_U_039_More_files_than_a_page_all_come_and_a_new_one_does_not_wait_for_them()
    {
        const int Count = FileCopies.PageSize + 300;
        var first = await _a.PutAsync(Png(200, 1));
        await using (var db = await _h.Factory.CreateDbContextAsync(Ct))
        {
            var row = await db.Files.AsNoTracking().SingleAsync(Ct);
            for (var i = 0; i < Count; i++)
            {
                var bytes = BitConverter.GetBytes(i);
                var sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
                var path = Path.Combine(_a.Directory, "blobs", sha256[..2], sha256[2..4], sha256);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllBytesAsync(path, bytes, Ct);
                var copy = db.Entry(row).CurrentValues.Clone().ToObject() as Internal.Storage.FileRecord;
                (copy!.Id, copy.Sha256, copy.Size, copy.CreatedAt) = (Guid.CreateVersion7(), sha256, bytes.Length, row.CreatedAt.AddHours(-1).AddSeconds(-i));
                db.Files.Add(copy);
                db.Blobs.Add(new Internal.Storage.BlobRecord { Node = _a.Id.Value, Sha256 = sha256, StoredAt = row.CreatedAt });
            }

            await db.SaveChangesAsync(Ct);
        }

        _way.Capacity = 10_000_000;
        for (var i = 0; i < 2; i++)
        {
            await _b.Copies.StepAsync(Ct);
        }

        (await _b.Copies.CountMissingAsync(Ct)).ShouldBe(Count + 1, "what is not asked for yet counts as well");
        var added = await _a.PutAsync(Png(200, 2));
        await _b.Copies.StepAsync(Ct);
        await using (var db = await _h.Factory.CreateDbContextAsync(Ct))
        {
            (await db.Blobs.AnyAsync(b => b.Sha256 == added.Sha256 && b.WantedAt != null, Ct)).ShouldBeTrue("the old ones do not hold it up");
            (await db.Blobs.CountAsync(b => b.WantedAt != null, Ct)).ShouldBeLessThanOrEqualTo(FileCopies.MaxAsked + 1);
        }

        await SettleAsync(100, _a, _b);

        _way.Sent.Distinct().Count().ShouldBe(Count + 2);
        File.Exists(_b.PathOf(first)).ShouldBeTrue();
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await SettleAsync(_a, _b);
        (await _b.Copies.CountMissingAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task FIL_U_040_Nothing_is_kept_of_somebody_who_waited_in_vain()
    {
        var file = await _a.PutAsync(Png(200, 1));
        var one = _b.Copies.FetchMissingAsync(file.Sha256, Ct).AsTask();
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var other = _b.Copies.FetchMissingAsync(file.Sha256, gone.Token).AsTask();
        await _h.Clock.WaitForTimersAsync(2, Ct);
        await gone.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(other);
        _b.Copies.AwaitedCount.ShouldBe(1, "the first one still waits");

        _h.Clock.Advance(FileCopies.FetchTimeout);

        await one;
        _b.Copies.AwaitedCount.ShouldBe(0);
    }

    internal static Task SettleAsync(params Node[] nodes) => SettleAsync(20, nodes);

    private static async Task SettleAsync(int rounds, params Node[] nodes)
    {
        var idle = 0;
        for (var i = 0; i < rounds; i++)
        {
            var worked = false;
            foreach (var node in nodes)
            {
                worked |= await node.Copies.StepAsync(Ct);
            }

            // A request alone is not work: the next round answers it.
            idle = worked ? 0 : idle + 1;
            if (idle == 2)
            {
                return;
            }
        }

        Assert.Fail("The nodes never have nothing to do.");
    }

    internal sealed class Node
    {
        private readonly StoreIdentity _identity;

        public Node(FilesHarness h, Way way, string name)
        {
            Directory = Path.Combine(h.Directory, name);
            Id = NodeId.New();
            way.Running.Add(Id);
            way.Members.Add(Id);
            var settings = h.Settings(Id, Directory);
            var blobs = new LocalBlobStore(Directory, Disk, settings.MinFreeBytes);
            var identity = new StoreIdentity(h.Factory, blobs, settings, Status, NullLogger<StoreIdentity>.Instance);
            Copies = new FileCopies(h.Factory, blobs, h.Categories, settings, identity, Status, way, h.Clock, NullLogger<FileCopies>.Instance);
            Store = new FileStore(h.Factory, blobs, h.Categories, Copies, [new ImageValidator()], h.Scanner, h.Audit, settings, Status, h.Clock,
                NullLogger<FileStore>.Instance, Copies);
            Collector = new FileGarbageCollector(h.Factory, blobs, settings, identity, Status, h.Clock, NullLogger<FileGarbageCollector>.Instance);
            Integrity = new FileIntegrityCheck(h.Factory, blobs, Repair, settings, identity, Status, h.Clock, NullLogger<FileIntegrityCheck>.Instance, way);
            _identity = identity;
        }

        public FileGarbageCollector Collector { get; }

        public FileIntegrityCheck Integrity { get; }

        public OneAfterTheOther Repair { get; } = new();

        public string Directory { get; }

        public NodeId Id { get; }

        public FakeDisk Disk { get; } = new();

        public FileStoreStatus Status { get; } = new();

        public FileCopies Copies { get; }

        public FileStore Store { get; }

        public async Task<Watchpoint.Files.Contracts.FileInfo> PutAsync(byte[] bytes, string category = Plan)
        {
            // As at the start of a node.
            await _identity.CheckAsync(Ct);
            return (await Store.PutAsync(NewPng(category: category), new MemoryStream(bytes), Ct)).Value;
        }

        public string PathOf(Watchpoint.Files.Contracts.FileInfo file) => Path.Combine(Directory, "blobs", file.Sha256[..2], file.Sha256[2..4], file.Sha256);

        public string[] Pieces() => System.IO.Directory.Exists(Path.Combine(Directory, "pieces")) ? System.IO.Directory.GetFiles(Path.Combine(Directory, "pieces")) : [];

        public string[] TempFiles() => System.IO.Directory.Exists(Path.Combine(Directory, "tmp")) ? System.IO.Directory.GetFiles(Path.Combine(Directory, "tmp")) : [];
    }

    /// <summary>Asks for content and lets the nodes work until it is there or cannot come: the tests share one connection, which does one thing at a time.</summary>
    internal sealed class OneAfterTheOther : IFileReplicator
    {
        public Func<string, Task> Fetch { get; set; } = _ => Task.CompletedTask;

        public ValueTask OnStoredAsync(Watchpoint.Files.Contracts.FileInfo file, CancellationToken ct) => ValueTask.CompletedTask;

        public async ValueTask<Stream?> FetchMissingAsync(string sha256, CancellationToken ct)
        {
            await Fetch(sha256);
            return null;
        }
    }

    internal sealed class Way : IFileTransport
    {
        public event Action? News;

        public HashSet<NodeId> Running { get; } = [];

        public IReadOnlySet<NodeId> Nodes => Running;

        public HashSet<NodeId> Members { get; } = [];

        IReadOnlySet<NodeId> IFileTransport.Members => Members;

        public Dictionary<string, byte[]> Objects { get; } = [];

        public List<string> Sent { get; } = [];

        public long Capacity { get; set; } = 10_000;

        public int? CutAfter { get; set; }

        public bool Reachable { get; set; } = true;

        public Action? Opened { get; set; }

        public ValueTask<FilesUnderway?> ListAsync(CancellationToken ct) =>
            ValueTask.FromResult(Reachable ? new FilesUnderway(Capacity, Objects.Values.Sum(o => (long)o.Length), Objects.Keys.ToHashSet()) : null);

        public async ValueTask SendAsync(string sha256, Stream content, CancellationToken ct)
        {
            var bytes = new MemoryStream();
            await content.CopyToAsync(bytes, ct);
            Objects[sha256] = bytes.ToArray();
            Sent.Add(sha256);
        }

        public ValueTask<Stream?> OpenAsync(string sha256, CancellationToken ct)
        {
            Opened?.Invoke();
            return ValueTask.FromResult<Stream?>(Objects.TryGetValue(sha256, out var bytes) ? new BodyStream(bytes, CutAfter) : null);
        }

        public ValueTask RemoveAsync(string sha256, CancellationToken ct)
        {
            Objects.Remove(sha256);
            return ValueTask.CompletedTask;
        }

        public ValueTask NotifyAsync(CancellationToken ct)
        {
            News?.Invoke();
            return ValueTask.CompletedTask;
        }
    }
}

internal static class WhileExtensions
{
    /// <summary>Does <paramref name="work"/> again and again until the task ends; the clock stands still, so only the work can end it.</summary>
    public static async Task<T> WhileAsync<T>(this Task<T> task, Func<Task> work)
    {
        while (!task.IsCompleted)
        {
            await work();
            await Task.Yield();
        }

        return await task;
    }
}
