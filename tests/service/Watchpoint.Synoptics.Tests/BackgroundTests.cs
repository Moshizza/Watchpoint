using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using Shouldly;
using SkiaSharp;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Synoptics.Contracts;
using Watchpoint.Synoptics.Internal.Backgrounds;
using Watchpoint.Synoptics.Internal.Reading;
using Xunit;
using static Watchpoint.Synoptics.Tests.Harness;
using TestIds = Watchpoint.Testing.Ids.TestIds;

namespace Watchpoint.Synoptics.Tests;

public sealed class BackgroundTests : IDisposable
{
    private readonly Harness _h = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    /// <summary>A PNG with a red square at the top left and blue elsewhere.</summary>
    private static byte[] Picture(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Blue);
            using var red = new SKPaint { Color = SKColors.Red };
            canvas.DrawRect(0, 0, Math.Min(600, width), Math.Min(600, height), red);
        }

        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>A PNG header that says any size, with a right checksum and no picture behind it.</summary>
    private static byte[] Header(int width, int height)
    {
        var png = Picture(1, 1);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), width);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), height);
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(29), Crc(png.AsSpan(12, 17)));
        return png;

        static uint Crc(ReadOnlySpan<byte> bytes)
        {
            var crc = 0xFFFFFFFFu;
            foreach (var b in bytes)
            {
                crc ^= b;
                for (var i = 0; i < 8; i++)
                {
                    crc = (crc >> 1) ^ (0xEDB88320u & (uint)-(int)(crc & 1));
                }
            }

            return ~crc;
        }
    }

    private async Task<(Kernel.Results.Result<System.Text.Json.JsonElement?> Result, List<int> Progress)> ProcessAsync(Guid file)
    {
        var service = _h.Get<BackgroundService>();
        var checkedFile = await service.CheckAsync(FileId.From(file), Alice, new FakeSight(), Ct);
        var progress = new Progress();

        // What the header says is refused at once, before a job; the rest is the job's to find.
        return checkedFile.TryGetValue(out var info, out var refused) ? (await service.ProcessAsync(info, Alice, progress, Ct), progress.Reported) : (refused, progress.Reported);
    }

    private async Task<Guid> TilesAsync(int width, int height)
    {
        var (result, _) = await ProcessAsync(_h.Files.Put(Picture(width, height), "image/png", by: Alice, name: "floor.png"));
        return result.ShouldBeSuccess()!.Value.GetProperty("file").GetGuid();
    }

    [Fact]
    public async Task SYN_U_013_A_picture_becomes_512_px_tiles_down_to_one_and_each_is_found_by_its_address()
    {
        TilePyramid.Of(512, 100).Levels.ShouldBe(1);
        TilePyramid.Of(513, 100).Levels.ShouldBe(2);
        var pyramid = TilePyramid.Of(1300, 700);
        pyramid.Levels.ShouldBe(3);
        pyramid.Size(0).ShouldBe((325, 175));
        pyramid.Size(1).ShouldBe((650, 350));
        pyramid.Tiles(2).ShouldBe((3, 2));
        pyramid.Count.ShouldBe(1 + 2 + 6);

        var (result, progress) = await ProcessAsync(_h.Files.Put(Picture(1300, 700), "image/png", by: Alice, name: "floor.png"));

        var answer = result.ShouldBeSuccess()!.Value;
        answer.GetProperty("kind").GetString().ShouldBe("tiles");
        answer.GetProperty("width").GetInt32().ShouldBe(1300);
        var file = answer.GetProperty("file").GetGuid();
        _h.Files.Names[file].ShouldBe("floor.wptiles");
        progress.ShouldBe(progress.Order());
        var reader = _h.Get<TileReader>();
        var sight = new FakeSight();
        (await reader.PyramidAsync(FileId.From(file), Alice, sight, Ct)).ShouldBeSuccess().ShouldBe(pyramid);
        foreach (var (z, x, y, width, height, red) in new[] { (0, 0, 0, 325, 175, true), (2, 0, 0, 512, 512, true), (2, 2, 1, 276, 188, false), (1, 1, 0, 138, 350, false) })
        {
            using var tile = SKBitmap.Decode((await reader.TileAsync(FileId.From(file), z, x, y, Alice, sight, Ct)).ShouldBeSuccess());
            (tile.Width, tile.Height).ShouldBe((width, height), $"{z}/{x}/{y}");
            (tile.GetPixel(10, 10).Red > 200).ShouldBe(red, $"{z}/{x}/{y}");
        }

        foreach (var (z, x, y) in new[] { (3, 0, 0), (0, 1, 0), (2, 0, 2), (-1, 0, 0), (2, -1, 0) })
        {
            (await reader.TileAsync(FileId.From(file), z, x, y, Alice, sight, Ct)).ShouldFailWith("files.file.not_found");
        }
    }

    [Fact]
    public async Task SYN_U_014_Tiles_are_under_the_files_own_rule_at_every_tile()
    {
        var file = await TilesAsync(600, 600);
        var plan = Plan(_h.DoorElement(1));
        plan["canvas"]!["background"] = new JsonObject { ["file"] = file.ToString(), ["kind"] = "tiles" };
        await _h.ApplyAsync(1, Entry(plan));
        var reader = _h.Get<TileReader>();
        var guard = new FakeSight { Devices = [_h.Door], Covered = [], Configured = [] };

        (await reader.TileAsync(FileId.From(file), 0, 0, 0, Bob, guard, Ct)).ShouldBeSuccess();

        // The right goes: the next tile is refused, whatever was served before.
        guard.Devices = [];
        (await reader.TileAsync(FileId.From(file), 0, 0, 0, Bob, guard, Ct)).ShouldFailWith("files.file.not_found");
        (await reader.PyramidAsync(FileId.From(file), Bob, guard, Ct)).ShouldFailWith("files.file.not_found");
        (await reader.TileAsync(FileId.From(_h.Files.Put(Picture(1, 1), "image/png", by: Bob)), 0, 0, 0, Bob, new FakeSight(), Ct))
            .ShouldFailWith("files.file.not_found"); // A plan picture is not an archive.
    }

    [Fact]
    public async Task SYN_U_015_A_small_svg_stays_vector_and_a_large_one_is_refused()
    {
        static byte[] Svg(int nodes, int padding = 0) =>
            Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\">" + string.Concat(Enumerable.Repeat("<g/>", nodes - 1)) + new string(' ', padding) + "</svg>");
        var small = _h.Files.Put(Svg(50_000), "image/svg+xml", by: Alice);
        var many = _h.Files.Put(Svg(50_001), "image/svg+xml", by: Alice);
        var heavy = _h.Files.Put(Svg(2, padding: 5 * 1024 * 1024), "image/svg+xml", by: Alice);

        var answer = (await ProcessAsync(small)).Result.ShouldBeSuccess()!.Value;

        answer.GetProperty("kind").GetString().ShouldBe("svg");
        answer.GetProperty("file").GetGuid().ShouldBe(small);
        foreach (var refused in new[] { many, heavy })
        {
            (await ProcessAsync(refused)).Result.ShouldFailWith(SynopticErrors.BackgroundTooLarge);

            // The same rule holds for a document that names the file without having asked.
            var plan = Plan();
            plan["canvas"]!["background"] = new JsonObject { ["file"] = refused.ToString(), ["kind"] = "svg" };
            (await _h.ProblemsAsync(plan)).ShouldHaveSingleItem().Code.ShouldBe(SynopticErrors.BackgroundTooLarge);
        }
    }

    [Fact]
    public async Task SYN_U_124_A_broken_or_lying_picture_ends_in_an_error_of_the_job_and_leaves_nothing()
    {
        var whole = Picture(800, 800);
        foreach (var (content, type, code) in new[]
        {
            (whole[..(whole.Length / 2)], "image/png", SynopticErrors.BackgroundUnsupported),
            (whole[..20], "image/png", SynopticErrors.BackgroundUnsupported),
            (Header(20_000, 20_000), "image/png", SynopticErrors.BackgroundTooLarge),
            (Header(5_000, 5_000), "image/png", SynopticErrors.BackgroundUnsupported),
            (new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3 }, "image/jpeg", SynopticErrors.BackgroundUnsupported),
        })
        {
            var file = _h.Files.Put(content, type, by: Alice);
            var before = _h.Files.Contents.Count;

            var error = (await ProcessAsync(file)).Result.ShouldFailWith(code);

            _h.Files.Contents.Count.ShouldBe(before);
            if (code == SynopticErrors.BackgroundTooLarge)
            {
                error.Args["width"].ShouldBe(20_000);
                error.Args["maxPixels"].ShouldBe(100_000_000L);
            }
        }
    }

    [Fact]
    public async Task SYN_U_125_A_cancelled_job_leaves_no_file_behind_and_can_be_asked_again()
    {
        var file = _h.Files.Put(Picture(1300, 700), "image/png", by: Alice);
        var service = _h.Get<BackgroundService>();
        var info = (await service.CheckAsync(FileId.From(file), Alice, new FakeSight(), Ct)).ShouldBeSuccess();
        using var cancel = new CancellationTokenSource();
        var before = Directory.GetFiles(Path.GetTempPath(), "wp-tiles-*").Length;

        await Should.ThrowAsync<OperationCanceledException>(() => service.ProcessAsync(info, Alice, new Progress(_ => cancel.Cancel()), cancel.Token));

        Directory.GetFiles(Path.GetTempPath(), "wp-tiles-*").Length.ShouldBe(before);
        _h.Files.Contents.Count.ShouldBe(1);
        (await service.ProcessAsync(info, Alice, new Progress(), Ct)).ShouldBeSuccess();
    }

    [Fact]
    public async Task SYN_U_126_Only_a_plan_file_the_caller_may_read_can_be_processed()
    {
        var theirs = _h.Files.Put(Picture(10, 10), "image/png", by: Bob);
        var service = _h.Get<BackgroundService>();
        var nobody = new FakeSight { Devices = [], Covered = [], Configured = [] };

        (await service.CheckAsync(FileId.From(theirs), Alice, nobody, Ct)).ShouldFailWith("files.file.not_found");
        (await service.CheckAsync(FileId.From(_h.Files.Put(Picture(10, 10), "image/png", "video.export", Alice)), Alice, new FakeSight(), Ct)).ShouldFailWith("files.file.not_found");
        (await service.CheckAsync(FileId.From(_h.Files.Put([1], "application/pdf", by: Alice)), Alice, new FakeSight(), Ct)).ShouldFailWith(SynopticErrors.BackgroundUnsupported);
    }

    [Fact]
    public async Task SYN_U_009_Publishing_keeps_a_small_picture_of_the_raster_background_only()
    {
        var tiles = await TilesAsync(1300, 700);
        var picture = _h.Files.Put(Picture(1000, 500), "image/png", by: Alice);
        var reader = _h.Get<SynopticReader>();
        foreach (var (file, kind, id, width, height) in new[] { (tiles, "tiles", TestIds.Uuid(101), 320, 172), (picture, "image", TestIds.Uuid(102), 320, 160) })
        {
            var plan = Plan(_h.DoorElement(1));
            plan["id"] = id.ToString();
            plan["canvas"]!["background"] = new JsonObject { ["file"] = file.ToString(), ["kind"] = kind };
            await _h.ApplyAsync(1, Entry(plan, id: id));

            using var thumbnail = SKBitmap.Decode((await reader.ThumbnailAsync(id, new FakeSight(), Ct)).ShouldBeSuccess());
            (thumbnail.Width, thumbnail.Height).ShouldBe((width, height), kind);
            (await reader.ThumbnailAsync(id, new FakeSight { Devices = [], Covered = [] }, Ct)).ShouldFailWith(SynopticErrors.NotFound);
        }

        await _h.ApplyAsync(2, Entry(Plan()));

        (await reader.ThumbnailAsync(PlanId, new FakeSight(), Ct)).ShouldFailWith(SynopticErrors.NotFound);
        (await reader.ListAsync(new FakeSight(), null, null, null, Ct)).Select(p => p.Thumbnail).ShouldBe([false, true, true]);
    }

    [Fact]
    public async Task SYN_U_017_The_symbols_are_those_of_the_types_and_those_of_the_site_the_user_may_see()
    {
        var symbol = _h.Files.Put([1], "image/svg+xml", "synoptic.symbol", Bob, "pump.svg");
        await _h.ApplyAsync(1, Entry(new JsonObject
        {
            ["id"] = TestIds.Uuid(900).ToString(),
            ["name"] = new JsonObject { ["en"] = "Door block", ["fr"] = "Bloc porte" },
            ["parameters"] = new JsonArray(),
            ["elements"] = new JsonArray(new JsonObject { ["type"] = "icon", ["icon"] = "door-open" }),
        }, id: TestIds.Uuid(900), type: "synoptics.smartSymbol"));
        var library = _h.Get<SymbolLibrary>();

        var symbols = await library.ListAsync("fr", Alice, new FakeSight { Configured = [] }, Ct);

        symbols.Types.ShouldBe(["ac.door"]);
        symbols.Site.ShouldHaveSingleItem().ShouldBe(new SiteSymbol(symbol, "pump.svg", "image/svg+xml"));
        symbols.Smart.ShouldHaveSingleItem().Name.ShouldBe("Bloc porte");
        var none = await library.ListAsync("en", Alice, new FakeSight { Looking = false, Configured = [] }, Ct);
        (none.Types.Count, none.Site.Count, none.Smart.Count).ShouldBe((0, 0, 0));
    }

    private sealed class Progress(Action<int>? then = null) : IJobProgress
    {
        public List<int> Reported { get; } = [];

        public void Report(int percent, string? messageKey = null)
        {
            Reported.Add(percent);
            then?.Invoke(percent);
        }
    }
}
