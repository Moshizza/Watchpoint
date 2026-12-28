using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal.Copies;
using Watchpoint.Files.Internal.Lifecycle;
using Watchpoint.Files.Internal.Storage;
using Xunit;
using static Watchpoint.Files.Tests.FileCopyTests;
using static Watchpoint.Files.Tests.FilesHarness;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Files.Tests;

/// <summary>Deleted files go and damaged ones come back on every node of a cluster (spec FIL §7).</summary>
[Trait("layer", "U")]
[Trait("spec", "FIL")]
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class FileCleaningTests : IDisposable
{
    private readonly FilesHarness _h = new();
    private readonly Way _way = new();
    private readonly Node _a;
    private readonly Node _b;
    private readonly Node _c;

    public FileCleaningTests()
    {
        _a = new Node(_h, _way, "a");
        _b = new Node(_h, _way, "b");
        _c = new Node(_h, _way, "c");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task FIL_U_042_A_purged_file_goes_from_every_node_also_from_one_that_was_away_or_that_stored_it_and_is_gone()
    {
        var file = await _a.PutAsync(Png(100, 1));
        await SettleAsync(_a, _b, _c);
        new[] { _a, _b, _c }.ShouldAllBe(n => File.Exists(n.PathOf(file)));
        (await _a.Store.DeleteAsync(file.Id, "test", Ct)).IsSuccess.ShouldBeTrue();
        _way.Running.Remove(_a.Id);
        _way.Running.Remove(_c.Id);

        _h.Clock.Advance(TimeSpan.FromDays(6));
        await _b.Collector.RunAsync(Ct);
        File.Exists(_b.PathOf(file)).ShouldBeTrue("the seven days are not over");
        _h.Clock.Advance(TimeSpan.FromDays(2));
        (await _b.Collector.RunAsync(Ct)).ShouldBe(new GcReport(0, 1, 100));

        File.Exists(_b.PathOf(file)).ShouldBeFalse();
        (await _b.Store.SampleAsync(Ct)).OpenPurges.ShouldBeEmpty("a node has some time for it");
        _h.Clock.Advance(TimeSpan.FromHours(3));
        (await _b.Store.SampleAsync(Ct)).OpenPurges.ShouldBe([new OpenPurges(_a.Id, 1), new OpenPurges(_c.Id, 1)], ignoreOrder: true);

        // Back after weeks.
        _h.Clock.Advance(TimeSpan.FromDays(30));
        (await _c.Collector.RunAsync(Ct)).ShouldBe(new GcReport(0, 0, 100));
        File.Exists(_c.PathOf(file)).ShouldBeFalse();
        (await _b.Store.SampleAsync(Ct)).OpenPurges.ShouldBe([new OpenPurges(_a.Id, 1)]);
    }

    [Fact]
    public async Task FIL_U_043_Content_that_a_file_has_again_stays_when_the_order_comes()
    {
        var file = await _a.PutAsync(Png(100, 1));
        await SettleAsync(_a, _b, _c);
        await _a.Store.DeleteAsync(file.Id, "test", Ct);
        _h.Clock.Advance(TimeSpan.FromDays(8));
        await _a.Collector.RunAsync(Ct);

        var again = await _b.PutAsync(Png(100, 1));
        (await _b.Collector.RunAsync(Ct)).FreedBytes.ShouldBe(0);
        (await _c.Collector.RunAsync(Ct)).FreedBytes.ShouldBe(0);
        await SettleAsync(_a, _b, _c);

        foreach (var node in new[] { _a, _b, _c })
        {
            File.Exists(node.PathOf(again)).ShouldBeTrue();
            (await node.Collector.RunAsync(Ct)).FreedBytes.ShouldBe(0);
        }

        _h.Clock.Advance(TimeSpan.FromHours(3));
        (await _a.Store.SampleAsync(Ct)).OpenPurges.ShouldBeEmpty();
    }

    [Fact]
    public async Task FIL_U_044_A_damaged_copy_comes_back_from_another_node_and_waits_for_one_that_is_away()
    {
        var bytes = Png(100, 1);
        var file = await _a.PutAsync(bytes);
        await SettleAsync(_a, _b);
        await DamageAsync(_b, file);

        (await CheckAsync(_b, _a, _b)).ShouldBe(0);
        (await File.ReadAllBytesAsync(_b.PathOf(file), Ct)).ShouldBe(bytes);

        _way.Running.Remove(_a.Id);
        await DamageAsync(_b, file);
        (await CheckAsync(_b, _b)).ShouldBe(0);

        (await _b.Store.GetInfoAsync(file.Id, Ct)).Value.State.ShouldBe(FileState.Available);
        (await _b.Store.OpenAsync(file.Id, null, Ct)).IsSuccess.ShouldBeFalse("nobody gets the damaged content");
        (await _b.Store.SampleAsync(Ct)).IntegrityIssues.ShouldBe(1);
        (await CheckAsync(_b, _b)).ShouldBe(0, "it still waits");

        _way.Running.Add(_a.Id);
        await SettleAsync(_a, _b);
        (await File.ReadAllBytesAsync(_b.PathOf(file), Ct)).ShouldBe(bytes);
        (await _b.Store.SampleAsync(Ct)).IntegrityIssues.ShouldBe(0);
        Directory.GetFiles(Path.GetDirectoryName(_b.PathOf(file))!).ShouldBe([_b.PathOf(file)]);
    }

    [Fact]
    public async Task FIL_U_048_A_good_copy_that_comes_while_the_damaged_one_is_set_aside_stays()
    {
        var bytes = Png(100, 1);
        var file = await _a.PutAsync(bytes);
        await SettleAsync(_a, _b);
        await DamageAsync(_b, file);
        var came = false;
        _b.Integrity.SettingAside = async () =>
        {
            await SettleAsync(_a, _b);
            came = (await File.ReadAllBytesAsync(_b.PathOf(file), Ct)).AsSpan().SequenceEqual(bytes);
        };

        (await _b.Integrity.RunAsync(Ct)).ShouldBe(0);

        came.ShouldBeTrue();
        (await File.ReadAllBytesAsync(_b.PathOf(file), Ct)).ShouldBe(bytes);
        (await _b.Store.SampleAsync(Ct)).IntegrityIssues.ShouldBe(0);
        Directory.GetFiles(Path.GetDirectoryName(_b.PathOf(file))!).ShouldBe([_b.PathOf(file)]);
    }

    [Fact]
    public async Task FIL_U_049_Content_with_an_order_that_is_not_carried_out_yet_is_not_unknown()
    {
        var file = await _a.PutAsync(Png(100, 1));
        await using (var db = await _h.Factory.CreateDbContextAsync(Ct))
        {
            await db.Files.ExecuteDeleteAsync(Ct);
            await db.OrderPurgeAsync(_a.Id.Value, file.Sha256, _h.Clock.GetUtcNow() + TimeSpan.FromDays(1), Ct);
        }

        (await _a.Collector.RunAsync(Ct)).ShouldBe(new GcReport(0, 0, 0));
        (await _a.Store.SampleAsync(Ct)).Unknown.ShouldBe(0);

        _h.Clock.Advance(TimeSpan.FromDays(1));
        (await _a.Collector.RunAsync(Ct)).ShouldBe(new GcReport(0, 0, 100));
        File.Exists(_a.PathOf(file)).ShouldBeFalse();
    }

    [Fact]
    public async Task FIL_U_045_Files_are_set_aside_only_when_no_node_of_the_cluster_has_a_good_copy()
    {
        var both = await _a.PutAsync(Png(100, 1));
        await SettleAsync(_a, _b);

        // Damaged on both: the first one waits for the second one.
        await DamageAsync(_a, both);
        await DamageAsync(_b, both);
        _way.Running.Remove(_b.Id);
        (await CheckAsync(_a, _a)).ShouldBe(0);
        (await _a.Store.GetInfoAsync(both.Id, Ct)).Value.State.ShouldBe(FileState.Available);
        _way.Running.Add(_b.Id);
        (await CheckAsync(_b, _b)).ShouldBe(1);
        (await _a.Store.GetInfoAsync(both.Id, Ct)).Value.State.ShouldBe(FileState.Quarantined);

        // A node that was removed is not waited for; as long as nobody knows who belongs to the cluster, nothing is set aside.
        var removed = await _a.PutAsync(Png(100, 2));
        await SettleAsync(_a, _b);
        await DamageAsync(_a, removed);
        _way.Running.Remove(_b.Id);
        _way.Members.Clear();
        (await CheckAsync(_a, _a)).ShouldBe(0);
        _way.Members.Add(_a.Id);
        (await CheckAsync(_a, _a)).ShouldBe(1, "also after its damaged content was moved");
        (await _a.Store.GetInfoAsync(removed.Id, Ct)).Value.State.ShouldBe(FileState.Quarantined);
    }

    [Fact]
    public async Task FIL_U_046_Files_on_one_node_only_and_files_too_large_to_copy_are_counted()
    {
        _way.Running.Remove(_b.Id);
        _way.Running.Remove(_c.Id);
        await _a.PutAsync(Png(100, 1));
        var large = await _a.PutAsync(Png(100, 2));
        await using (var db = await _h.Factory.CreateDbContextAsync(Ct))
        {
            await db.Files.Where(f => f.Id == large.Id.Value).ExecuteUpdateAsync(s => s.SetProperty(f => f.Size, FileCopies.MaxFileBytes + 1), Ct);
        }

        await SettleAsync(_a);
        var fresh = await _a.Store.SampleAsync(Ct);
        (fresh.CopiesAlone, fresh.CopiesLeftOut).ShouldBe((0, 1), "a new file has some time to be copied");

        _h.Clock.Advance(FileCopies.LookAllAfter + TimeSpan.FromSeconds(1));
        await SettleAsync(_a);
        (await _a.Store.SampleAsync(Ct)).CopiesAlone.ShouldBe(1);

        _way.Running.Add(_b.Id);
        await SettleAsync(_a, _b);
        _h.Clock.Advance(FileCopies.LookAllAfter + TimeSpan.FromSeconds(1));
        await SettleAsync(_a, _b);
        (await _a.Store.SampleAsync(Ct)).CopiesAlone.ShouldBe(0);

        // Alone in the cluster: there is nobody to copy to.
        _way.Members.Clear();
        _way.Members.Add(_a.Id);
        _way.Running.Remove(_b.Id);
        _h.Clock.Advance(FileCopies.LookAllAfter + TimeSpan.FromSeconds(1));
        await SettleAsync(_a);
        (await _a.Store.SampleAsync(Ct)).CopiesAlone.ShouldBe(0);
    }

    private static Task DamageAsync(Node node, FileInfo file) => File.WriteAllBytesAsync(node.PathOf(file), Png(100, 99), Ct);

    /// <summary>The check of one node while <paramref name="running"/> copy.</summary>
    private Task<int> CheckAsync(Node node, params Node[] running)
    {
        node.Repair.Fetch = async sha256 =>
        {
            var others = running.Select(n => n.Id.Value).Where(n => n != node.Id.Value).ToList();
            await using var db = await _h.Factory.CreateDbContextAsync(Ct);
            if (await db.Blobs.AnyAsync(b => b.Sha256 == sha256 && b.StoredAt != null && others.Contains(b.Node), Ct))
            {
                await db.WantBlobAsync(node.Id.Value, sha256, _h.Clock.GetUtcNow(), Ct);
                await SettleAsync(running);
            }
        };
        return node.Integrity.RunAsync(Ct);
    }
}
