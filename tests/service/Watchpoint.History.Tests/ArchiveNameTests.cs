using System.Diagnostics.CodeAnalysis;
using Shouldly;
using Watchpoint.History.Internal.Archive;
using Watchpoint.Storage.Contracts;
using Xunit;

namespace Watchpoint.History.Tests;

/// <summary>Two processes on one archive folder (spec HIS §11).</summary>
[Trait("layer", "U")]
[Trait("spec", "HIS")]
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class ArchiveNameTests : IDisposable
{
    private static readonly HistoryArchiveTable _table = new("events", [new("id", HistoryArchiveType.Uuid)], "id", null);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("wp-archive-");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public async Task HIS_U_097_Two_that_write_the_same_file_at_once_do_not_touch_each_other()
    {
        var day = new DateOnly(2026, 11, 3);
        var (slow, fast) = (Guid.NewGuid(), Guid.NewGuid());
        var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<HistoryArchiveRows> SlowAsync()
        {
            begun.SetResult();
            await goOn.Task;
            yield return Row(slow);
        }

        async IAsyncEnumerable<HistoryArchiveRows> FastAsync()
        {
            await Task.CompletedTask;
            yield return Row(fast);
        }

        var writing = Folder().WriteAsync(_table, day, 1, SlowAsync(), Ct);
        await begun.Task;
        await Folder().WriteAsync(_table, day, 1, FastAsync(), Ct);
        goOn.SetResult();

        (await Should.ThrowAsync<ArchiveException>(writing)).Reason.ShouldBe("file_exists");
        (await Folder().KnownAsync(_table, day, Ct)).Keys.ToArray().ShouldBe([fast], "the first file stays as it is");
        _root.GetFiles("*", SearchOption.AllDirectories).ShouldHaveSingleItem("nothing is left of the other");

        // The identity of the folder is given once too.
        var id = Guid.NewGuid();
        await Folder().SetIdAsync(id, Ct);
        await Should.ThrowAsync<ArchiveException>(() => Folder().SetIdAsync(Guid.NewGuid(), Ct));
        (await Folder().GetIdAsync(Ct)).ShouldBe(id);
        _root.GetFiles().ShouldHaveSingleItem().Name.ShouldBe(ArchiveFolder.Marker);
    }

    private static HistoryArchiveRows Row(Guid id) => new(1, [new Guid?[] { id }]);

    private ArchiveFolder Folder() => new(_root.FullName, new ParquetArchiveFormat());
}
