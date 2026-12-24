using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Shouldly;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Xunit;
using static Watchpoint.Files.Tests.FilesHarness;

namespace Watchpoint.Files.Tests;

[Trait("layer", "U")]
[Trait("spec", "FIL")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class FileReferenceTests : IDisposable
{
    private readonly FilesHarness _h = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task FIL_U_013_References_are_added_once_removed_and_replaced_per_entity()
    {
        var a = await _h.PutAsync(Png(40, 1));
        var b = await _h.PutAsync(Png(40, 2));
        var entity = Guid.CreateVersion7();
        var background = new FileRef(a.Id, "syn", "synoptic", entity, "background");

        (await _h.Store.AddAsync(background, Ct)).IsSuccess.ShouldBeTrue();
        (await _h.Store.AddAsync(background, Ct)).IsSuccess.ShouldBeTrue();
        (await _h.Store.GetAsync(a.Id, Ct)).ShouldBe([background]);

        var replaced = new FileRef(b.Id, "syn", "synoptic", entity);
        (await _h.Store.ReplaceForEntityAsync("syn", "synoptic", entity, [replaced], null, null, Ct)).IsSuccess.ShouldBeTrue();
        (await _h.Store.GetAsync(a.Id, Ct)).ShouldBeEmpty();
        (await _h.Store.GetAsync(b.Id, Ct)).ShouldBe([replaced]);

        (await _h.Store.RemoveAsync(replaced, Ct)).IsSuccess.ShouldBeTrue();
        (await _h.Store.RemoveAsync(replaced, Ct)).IsSuccess.ShouldBeTrue();
        (await _h.Store.GetAsync(b.Id, Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task FIL_U_013_A_file_that_does_not_exist_cannot_be_referenced_and_nothing_changes()
    {
        var a = await _h.PutAsync(Png());
        var entity = Guid.CreateVersion7();
        var kept = new FileRef(a.Id, "syn", "synoptic", entity);
        await _h.Store.AddAsync(kept, Ct);
        var unknown = new FileRef(FileId.New(), "syn", "synoptic", entity);

        (await _h.Store.AddAsync(unknown, Ct)).Error.Code.Value.ShouldBe(FileErrors.FileNotFound);
        (await _h.Store.ReplaceForEntityAsync("syn", "synoptic", entity, [unknown], null, null, Ct)).Error.Code.Value
            .ShouldBe(FileErrors.FileNotFound);
        (await _h.Store.GetAsync(a.Id, Ct)).ShouldBe([kept]);
    }

    [Fact]
    public async Task FIL_U_013_A_rollback_of_the_callers_transaction_leaves_the_references()
    {
        var a = await _h.PutAsync(Png());
        var entity = Guid.CreateVersion7();
        await using var db = _h.Factory.CreateDbContext();
        await db.Database.OpenConnectionAsync(Ct);
        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            var connection = db.Database.GetDbConnection();
            (await _h.Store.ReplaceForEntityAsync("syn", "synoptic", entity, [new FileRef(a.Id, "syn", "synoptic", entity)],
                connection, transaction.GetDbTransaction(), Ct)).IsSuccess.ShouldBeTrue();
            await transaction.RollbackAsync(Ct);
        }

        (await _h.Store.GetAsync(a.Id, Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task FIL_U_013_A_file_is_stored_with_its_first_reference()
    {
        var entity = Guid.CreateVersion7();
        var file = NewPng() with { InitialReference = new FileRef(default, "syn", "synoptic", entity) };

        var info = await _h.PutAsync(Png(), file);

        (await _h.Store.GetAsync(info.Id, Ct)).ShouldBe([new FileRef(info.Id, "syn", "synoptic", entity)]);
    }
}
