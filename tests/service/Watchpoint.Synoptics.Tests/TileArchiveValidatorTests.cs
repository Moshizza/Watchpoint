using System.Buffers.Binary;
using Shouldly;
using SkiaSharp;
using Watchpoint.Files.Contracts;
using Watchpoint.Synoptics.Internal.Backgrounds;
using Xunit;

namespace Watchpoint.Synoptics.Tests;

public sealed class TileArchiveValidatorTests
{
    private static readonly TilePyramid _pyramid = TilePyramid.Of(1100, 700);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static byte[] Archive()
    {
        using var picture = new SKBitmap(_pyramid.Width, _pyramid.Height);
        using var target = new MemoryStream();
        TileArchive.Write(target, _pyramid, Pictures.Tiles(picture, _pyramid, null, Ct));
        return target.ToArray();
    }

    private static async Task<bool> AcceptedAsync(byte[] archive, bool generated = false)
    {
        var result = await new TileArchiveValidator().ValidateAsync(new MemoryStream(archive),
            new NewFile("floor.wptiles", TileArchive.ContentType, "synoptic.tiles", null, "synoptics", Generated: generated), Ct);
        if (!result.IsSuccess)
        {
            result.Error.Code.Value.ShouldBe(FileErrors.ContentInvalid);
            result.Error.Args["check"].ShouldBe("tiles");
        }

        return result.IsSuccess;
    }

    [Fact]
    public async Task SYN_U_189_A_tile_archive_from_elsewhere_holds_what_one_made_here_does()
    {
        _pyramid.Count.ShouldBeGreaterThan(6);
        (await AcceptedAsync(Archive())).ShouldBeTrue();
        (await AcceptedAsync([1, 2, 3], generated: true)).ShouldBeTrue();
    }

    [Theory]
    [InlineData("other", 0)]
    [InlineData("magic", 0)]
    [InlineData("width", 4)]
    [InlineData("levels", 16)]
    [InlineData("offset", 20)]
    [InlineData("size", 20 + 8)]
    [InlineData("signature", 0)]
    [InlineData("dimensions", 0)]
    [InlineData("rest", 0)]
    [InlineData("cut", 0)]
    [InlineData("header only", 0)]
    public async Task SYN_U_190_An_archive_with_anything_else_in_it_is_refused(string what, int at)
    {
        var archive = Archive();
        var last = BinaryPrimitives.ReadInt64LittleEndian(archive.AsSpan(20 + ((_pyramid.Count - 1) * 12)));
        switch (what)
        {
            case "other": archive = "<html><script>x</script></html>"u8.ToArray(); break;
            case "signature": archive[last] = (byte)'<'; break;
            case "dimensions": archive[last + 23]++; break;
            case "rest": archive = [.. archive, 0]; break;
            case "cut": archive = archive[..^1]; break;
            case "header only": archive = archive[..20]; break;
            default: archive[at]++; break;
        }

        (await AcceptedAsync(archive)).ShouldBeFalse();
    }
}
