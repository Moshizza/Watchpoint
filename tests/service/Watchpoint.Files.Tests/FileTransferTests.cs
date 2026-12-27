using System.Text;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal;
using Watchpoint.Files.Internal.Access;
using Watchpoint.Files.Internal.Validation;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Xunit;
using static Watchpoint.Files.Tests.FilesHarness;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Files.Tests;

/// <summary>What a module needs to carry files from one site to another (spec FIL §4).</summary>
[Trait("layer", "U")]
[Trait("spec", "FIL")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class FileTransferTests : IDisposable
{
    private readonly FilesHarness _h = new();
    private readonly SendersOnly _policy = new();
    private readonly FileHttpTests.FakeUser _alice = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FileTransfer Transfer => new(_h.Store, new FileAccessControl([_policy], _h.Store, _h.Store));

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task FIL_U_021_An_expected_hash_must_match_and_a_check_keeps_nothing()
    {
        var file = NewPng() with { ExpectedSha256 = Hash(Png(41)) };
        (await _h.Store.PutAsync(file, new MemoryStream(Png()), Ct)).Error.Code.Value.ShouldBe(FileErrors.UploadHashMismatch);
        (await Transfer.CheckAsync(file, new MemoryStream(Png()), Ct)).Error.Code.Value.ShouldBe(FileErrors.UploadHashMismatch);
        (await Transfer.CheckAsync(NewPng(), new MemoryStream(Encoding.UTF8.GetBytes("no picture")), Ct)).Error.Code.Value.ShouldBe(FileErrors.TypeMismatch);

        (await Transfer.CheckAsync(NewPng() with { ExpectedSha256 = Hash(Png()) }, new MemoryStream(Png()), Ct)).Value.ShouldBe(Hash(Png()));

        // Cut off while the content is scanned.
        using (var stop = new CancellationTokenSource())
        {
            _h.Scanner.Scanning = stop.Cancel;
            await Should.ThrowAsync<OperationCanceledException>(() => Transfer.CheckAsync(NewPng(), new MemoryStream(Png()), stop.Token));
            _h.Scanner.Scanning = null;
        }

        _h.TempFiles().ShouldBeEmpty();
        _h.Scanner.Result = new ScanResult(ScanVerdict.Infected, "test");
        (await Transfer.CheckAsync(NewPng(), new MemoryStream(Png()), Ct)).Error.Code.Value.ShouldBe(FileErrors.Infected);

        await using var db = _h.Factory.CreateDbContext();
        (await db.Files.CountAsync(Ct)).ShouldBe(0);
        _h.TempFiles().ShouldBeEmpty();
        File.Exists(_h.BlobPath(Hash(Png()))).ShouldBeFalse();
        _h.Audit.Records.ShouldBeEmpty();
    }

    [Fact]
    public async Task FIL_U_022_The_same_content_is_found_only_among_the_files_the_user_may_read()
    {
        var sha = Hash(Png());
        await _h.PutAsync(Png(), NewPng() with { CreatedBy = UserId.New() });
        (await Transfer.FindSameAsync(Plan, sha, null, _alice, Ct)).ShouldBeNull();

        var older = await _h.PutAsync(Png(), NewPng() with { CreatedBy = _alice.UserId });
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        var newer = await _h.PutAsync(Png(), NewPng() with { CreatedBy = _alice.UserId });
        await _h.PutAsync(Png(), NewPng(category: Kept) with { CreatedBy = _alice.UserId });

        (await Transfer.FindSameAsync(Plan, sha, null, _alice, Ct))!.Id.ShouldBe(newer.Id);
        (await Transfer.FindSameAsync(Plan, sha.ToUpperInvariant(), older.Id, _alice, Ct))!.Id.ShouldBe(older.Id);
        (await Transfer.FindSameAsync(Plan, Hash(Png(41)), older.Id, _alice, Ct)).ShouldBeNull();

        // Lost content is no content: the caller stores its own.
        File.Delete(_h.BlobPath(sha));
        (await Transfer.FindSameAsync(Plan, sha, null, _alice, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task FIL_U_023_A_file_that_is_held_is_not_collected_before_the_grace_is_over_again()
    {
        var file = await _h.PutAsync(Png());
        _h.Clock.Advance(TimeSpan.FromHours(23));

        (await Transfer.HoldAsync(file.Id, Ct)).IsSuccess.ShouldBeTrue();
        _h.Clock.Advance(TimeSpan.FromHours(2));
        await _h.Collector.RunAsync(Ct);
        (await _h.Store.GetInfoAsync(file.Id, Ct)).IsSuccess.ShouldBeTrue();

        _h.Clock.Advance(TimeSpan.FromHours(23));
        await _h.Collector.RunAsync(Ct);
        (await _h.Store.GetInfoAsync(file.Id, Ct)).IsSuccess.ShouldBeFalse();
        (await Transfer.HoldAsync(file.Id, Ct)).Error.Code.Value.ShouldBe(FileErrors.FileNotFound);
    }

    [Fact]
    public async Task FIL_U_024_A_file_that_comes_with_something_else_needs_the_right_of_its_category()
    {
        (await Transfer.CanImportAsync(Plan, _alice, Ct)).ShouldBeFalse();
        _policy.Upload = true;
        (await Transfer.CanImportAsync(Plan, _alice, Ct)).ShouldBeTrue();
        (await Transfer.CanImportAsync(Kept, _alice, Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task FIL_U_025_A_validator_of_one_category_reads_only_the_files_of_it()
    {
        var store = _h.Create(_h.Node, validators: [new NoPlans(), new ImageValidator()]);

        (await store.PutAsync(NewPng(), new MemoryStream(Png()), Ct)).Error.Args["check"].ShouldBe("plan");
        (await store.PutAsync(NewPng(category: Kept), new MemoryStream(Png()), Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task FIL_U_026_An_opened_file_can_be_read_from_any_place_within_the_part_that_was_asked()
    {
        var bytes = Png(100);
        bytes[60] = 60;
        var file = await _h.PutAsync(bytes);
        await using var content = (await _h.Store.OpenAsync(file.Id, new ByteRange(50, 20), Ct)).Value;

        content.Stream.CanSeek.ShouldBeTrue();
        content.Stream.Seek(10, SeekOrigin.Begin).ShouldBe(10);
        content.Stream.ReadByte().ShouldBe(60);
        content.Stream.Seek(-1, SeekOrigin.End);
        (await content.Stream.ReadAsync(new byte[10], Ct)).ShouldBe(1);
        content.Stream.Position = 25;
        (await content.Stream.ReadAsync(new byte[10], Ct)).ShouldBe(0);
        Should.Throw<IOException>(() => content.Stream.Seek(-1, SeekOrigin.Begin));
    }

    [Fact]
    public async Task FIL_U_027_A_check_says_what_a_cleaned_drawing_becomes_and_cleaning_it_again_changes_nothing()
    {
        var file = NewPng("a.svg") with { ContentType = "image/svg+xml" };
        var drawing = Encoding.UTF8.GetBytes(
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10\" height=\"10\"><script>x</script><g id='a'>\n <text style=\"fill: red\">A &amp; é</text></g><rect width='1'/></svg>");
        var kept = (await Transfer.CheckAsync(file with { ExpectedSha256 = Hash(drawing) }, new MemoryStream(drawing), Ct)).Value;
        _h.TempFiles().ShouldBeEmpty();
        var first = await _h.PutAsync(drawing, file);
        kept.ShouldBe(first.Sha256);
        kept.ShouldNotBe(Hash(drawing));
        var again = await _h.PutAsync(await File.ReadAllBytesAsync(_h.BlobPath(first.Sha256), Ct), file);

        again.Sha256.ShouldBe(first.Sha256);
    }

    private sealed class SendersOnly : IFileAccessPolicy
    {
        public bool Upload { get; set; }

        public string Category => Plan;

        public ValueTask<bool> CanUploadAsync(UploadTarget? target, ICurrentUser user, CancellationToken ct) => ValueTask.FromResult(Upload);

        public ValueTask<bool> CanReadAsync(FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct) =>
            ValueTask.FromResult(file.CreatedBy == user.UserId);

        public ValueTask<bool> CanDeleteAsync(FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct) => ValueTask.FromResult(false);
    }

    private sealed class NoPlans : IFileValidator
    {
        public string? Category => Plan;

        public IReadOnlySet<string> ContentTypes { get; } = new HashSet<string> { "image/png" };

        public ValueTask<Result<ValidatedFile>> ValidateAsync(Stream content, NewFile file, CancellationToken ct) =>
            ValueTask.FromResult<Result<ValidatedFile>>(Error.Unprocessable(FileErrors.ContentInvalid, ("check", "plan")));
    }
}
