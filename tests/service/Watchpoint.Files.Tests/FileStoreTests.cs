using System.Text;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Xunit;
using static Watchpoint.Files.Tests.FilesHarness;

namespace Watchpoint.Files.Tests;

[Trait("layer", "U")]
[Trait("spec", "FIL")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class FileStoreTests : IDisposable
{
    private readonly FilesHarness _h = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task FIL_U_001_Put_stores_by_hash_leaves_no_tmp_and_dedups_identical_content()
    {
        var bytes = Png();
        var first = await _h.PutAsync(bytes);
        var second = await _h.PutAsync(bytes, NewPng("copy.png"));

        first.Sha256.ShouldBe(Hash(bytes));
        first.Size.ShouldBe(bytes.Length);
        first.State.ShouldBe(FileState.Available);
        second.Id.ShouldNotBe(first.Id);
        (await File.ReadAllBytesAsync(_h.BlobPath(first.Sha256), Ct)).ShouldBe(bytes);
        Directory.GetFiles(Path.Combine(_h.Directory, "blobs"), "*", SearchOption.AllDirectories).Length.ShouldBe(1);
        _h.TempFiles().ShouldBeEmpty();
        _h.Replicator.Stored.Count.ShouldBe(2);
    }

    [Fact]
    public async Task FIL_U_001_A_body_that_breaks_leaves_nothing()
    {
        var bytes = Png(100);

        await Should.ThrowAsync<IOException>(() => _h.Store.PutAsync(NewPng(), new BodyStream(bytes, failAfter: 30), Ct));

        _h.TempFiles().ShouldBeEmpty();
        File.Exists(_h.BlobPath(Hash(bytes))).ShouldBeFalse();
        await using var db = _h.Factory.CreateDbContext();
        (await db.Files.CountAsync(Ct)).ShouldBe(0);
    }

    [Theory]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData(@"C:\Windows\x.png", "x.png")]
    public async Task FIL_U_001_A_client_path_is_only_a_display_name(string given, string kept)
    {
        var info = await _h.PutAsync(Png(), NewPng(given));

        info.Name.ShouldBe(kept);
        Directory.GetFiles(_h.Directory, "*", SearchOption.AllDirectories).ShouldBe([_h.BlobPath(info.Sha256)]);
    }

    [Fact]
    public async Task FIL_U_002_Unknown_category_is_refused_before_reading_and_a_code_registers_once()
    {
        var body = new BodyStream(Png());

        var result = await _h.Store.PutAsync(NewPng(category: "nope.files"), body, Ct);

        result.Error.Code.Value.ShouldBe(FileErrors.CategoryUnknown);
        body.BytesRead.ShouldBe(0);
        Should.Throw<InvalidOperationException>(() => _h.Categories.Register(_h.Categories.Find(Plan)!));
    }

    [Fact]
    public async Task FIL_U_003_A_known_length_over_the_limit_is_refused_before_reading()
    {
        var content = new MemoryStream(Png(1001));

        var result = await _h.Store.PutAsync(NewPng(), content, Ct);

        result.Error.Code.Value.ShouldBe(FileErrors.SizeTooLarge);
        content.Position.ShouldBe(0);
    }

    [Fact]
    public async Task FIL_U_003_A_body_of_unknown_length_stops_at_the_limit()
    {
        var body = new BodyStream(Png(5000));

        var result = await _h.Store.PutAsync(NewPng(), body, Ct);

        result.Error.Code.Value.ShouldBe(FileErrors.SizeTooLarge);
        body.BytesRead.ShouldBeLessThanOrEqualTo(1007);
        _h.TempFiles().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("video/mp4")]
    [InlineData("text/html")]
    public async Task FIL_U_003_A_type_the_category_does_not_take_is_refused(string type)
    {
        var result = await _h.Store.PutAsync(NewPng() with { ContentType = type }, new MemoryStream(Png()), Ct);

        result.Error.Code.Value.ShouldBe(FileErrors.TypeNotAllowed);
    }

    [Theory]
    [InlineData("image/png", new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 })]
    [InlineData("image/jpeg", new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })]
    [InlineData("text/csv", new byte[] { (byte)'a', 0, (byte)'b' })]
    [InlineData("text/csv", new byte[] { (byte)'a', 0xC3 })]
    [InlineData("application/json", new byte[] { (byte)'h', (byte)'i' })]
    public async Task FIL_U_004_Bytes_that_are_not_the_declared_type_are_refused(string type, byte[] bytes)
    {
        var result = await _h.Store.PutAsync(NewPng() with { ContentType = type }, new MemoryStream(bytes), Ct);

        result.Error.Code.Value.ShouldBe(FileErrors.TypeMismatch);
        _h.TempFiles().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("text/csv; charset=utf-8", "text/csv", "a,b\r\n1,é\n")]
    [InlineData("application/json", "application/json", "\uFEFF {\"a\":1}")]
    public async Task FIL_U_004_Text_types_are_accepted(string declared, string stored, string text)
    {
        var info = await _h.PutAsync(Encoding.UTF8.GetBytes(text), NewPng() with { ContentType = declared });

        info.ContentType.ShouldBe(stored);
    }

    [Fact]
    public async Task FIL_U_004_Without_a_declared_type_the_bytes_decide()
    {
        (await _h.PutAsync(Png(), NewPng() with { ContentType = null })).ContentType.ShouldBe("image/png");
    }

    [Theory]
    [InlineData("image/svg+xml", "<svg xmlns=\"http://www.w3.org/2000/svg\"/>")]
    [InlineData("application/pdf", "%PDF-1.7\n")]
    public async Task FIL_U_004_Types_that_need_a_validator_are_refused_without_one(string type, string text)
    {
        var result = await _h.Store.PutAsync(NewPng() with { ContentType = type }, new MemoryStream(Encoding.UTF8.GetBytes(text)), Ct);

        result.Error.Code.Value.ShouldBe(FileErrors.TypeNotAllowed);
    }

    [Fact]
    public async Task FIL_U_016_The_quota_counts_every_file_of_the_category()
    {
        using var h = new FilesHarness(quota: 100);
        var first = await h.PutAsync(Png(60));

        // The same content again counts too: a quota must not tell that the content was already there.
        var result = await h.Store.PutAsync(NewPng(), new MemoryStream(Png(60)), Ct);

        result.Error.Code.Value.ShouldBe(FileErrors.QuotaExceeded);
        (await h.Store.CopyAsync(first.Id, Plan, null, Ct)).Error.Code.Value.ShouldBe(FileErrors.QuotaExceeded);
        h.TempFiles().ShouldBeEmpty();
        await h.PutAsync(Png(40, 2));
    }

    [Fact]
    public async Task FIL_U_017_An_upload_that_would_use_the_reserve_is_refused()
    {
        _h.Disk.Free = 150;

        var known = await _h.Store.PutAsync(NewPng(), new MemoryStream(Png(60)), Ct);
        var unknown = await _h.Store.PutAsync(NewPng(), new BodyStream(Png(60)), Ct);

        known.Error.Code.Value.ShouldBe(FileErrors.DiskFull);
        unknown.Error.Code.Value.ShouldBe(FileErrors.DiskFull);
        _h.TempFiles().ShouldBeEmpty();
    }

    [Fact]
    public async Task FIL_U_019_Copy_reuses_the_blob()
    {
        var source = await _h.PutAsync(Png());

        var copy = (await _h.Store.CopyAsync(source.Id, Plan, "other.png", Ct)).Value;

        copy.Id.ShouldNotBe(source.Id);
        copy.Sha256.ShouldBe(source.Sha256);
        copy.Name.ShouldBe("other.png");
        Directory.GetFiles(Path.Combine(_h.Directory, "blobs"), "*", SearchOption.AllDirectories).Length.ShouldBe(1);
    }

    [Fact]
    public async Task FIL_U_020_A_lost_blob_is_fetched_from_a_peer_or_reported_missing()
    {
        var bytes = Png();
        var info = await _h.PutAsync(bytes);
        File.Delete(_h.BlobPath(info.Sha256));

        (await _h.Store.OpenAsync(info.Id, null, Ct)).Error.Code.Value.ShouldBe(FileErrors.BlobMissing);

        _h.Replicator.Peers[info.Sha256] = Png(40, 9);
        (await _h.Store.OpenAsync(info.Id, null, Ct)).Error.Code.Value.ShouldBe(FileErrors.BlobMissing);

        _h.Replicator.Peers[info.Sha256] = bytes;
        await using var content = (await _h.Store.OpenAsync(info.Id, null, Ct)).Value;
        (await ReadAsync(content.Stream)).ShouldBe(bytes);
        _h.TempFiles().ShouldBeEmpty();
    }

    [Fact]
    public async Task FIL_U_020_Another_node_answers_elsewhere_and_still_gives_the_metadata()
    {
        var info = await _h.PutAsync(Png());
        var other = _h.Create(NodeId.New(), Path.Combine(_h.Directory, "other"));

        (await other.GetInfoAsync(info.Id, Ct)).Value.Sha256.ShouldBe(info.Sha256);
        var result = await other.OpenAsync(info.Id, null, Ct);

        result.Error.Code.Value.ShouldBe(FileErrors.BlobElsewhere);
        result.Error.Args["node"].ShouldBe(_h.Node.ToString());
    }

    [Fact]
    public async Task FIL_U_020_A_range_gives_exactly_those_bytes()
    {
        var bytes = Enumerable.Range(0, 40).Select(i => (byte)i).ToArray();
        ((ReadOnlySpan<byte>)Png(8)).CopyTo(bytes);
        var info = await _h.PutAsync(bytes);

        await using var middle = (await _h.Store.OpenAsync(info.Id, new ByteRange(10, 5), Ct)).Value;
        await using var tail = (await _h.Store.OpenAsync(info.Id, new ByteRange(35), Ct)).Value;

        (await ReadAsync(middle.Stream)).ShouldBe(bytes[10..15]);
        (middle.Offset, middle.Length).ShouldBe((10, 5));
        (await ReadAsync(tail.Stream)).ShouldBe(bytes[35..]);
        (await _h.Store.OpenAsync(info.Id, new ByteRange(40), Ct)).Error.Code.Value.ShouldBe(FileErrors.RangeInvalid);
    }

    private static async Task<byte[]> ReadAsync(Stream stream)
    {
        var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, Ct);
        return buffer.ToArray();
    }
}
