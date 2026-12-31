using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Drafts;
using Watchpoint.Files.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.IntegrationTests.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Synoptics.Internal.Reading;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

public sealed partial class SynopticConfigIntegrationTests
{
    private static readonly string[] _plansOnly = ["synoptics.document"];

    [Fact]
    public async Task CFG_I_034_A_plan_with_its_tiles_and_drawings_goes_to_another_site_over_http()
    {
        await using var source = await StartAsync("cfg-i034a", [], services => services.AddSingleton<ISights, SeesAll>(), new FilesModule(), new SynopticsModule());
        await using var target = await StartAsync("cfg-i034b", [], services => services.AddSingleton<ISights, SeesAll>(), new FilesModule(), new SynopticsModule());
        using var there = new HttpClient { BaseAddress = source.BaseAddress }.WithToken(TestApi.UserToken(_alice, administrator: true));
        using var here = new HttpClient { BaseAddress = target.BaseAddress }.WithToken(TestApi.UserToken(_alice, administrator: true));
        var files = source.Services.GetRequiredService<IFileStore>();
        var tiles = await TilesAsync(there, (await files.PutAsync(new NewFile("floor.png", "image/png", "synoptic.plan", _alice, null), new MemoryStream(OnePixel()), Ct)).Value.Id);
        var drawing = (await files.PutAsync(new NewFile("logo.svg", "image/svg+xml", "synoptic.plan", _alice, null),
            new MemoryStream(Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"5\" height=\"5\"><rect width=\"5\" height=\"5\"/></svg>")), Ct)).Value.Id;
        var (plan, layer) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await PublishAsync(source, ("synoptics.document", plan, EntryOperation.Create, $$$"""
            {"schemaVersion":1,"id":"{{{plan}}}","kind":"plan","name":{"en":"Ground floor"},
             "canvas":{"width":1,"height":1,"background":{"file":"{{{tiles}}}","kind":"tiles"}},
             "layers":[{"id":"{{{layer}}}","name":{"en":"Devices"}}],
             "elements":[{"id":"{{{Guid.CreateVersion7()}}}","type":"image","layer":"{{{layer}}}","file":"{{{drawing.Value}}}","x":0,"y":0,"w":1,"h":1}]}
            """));

        using var exported = await there.PostAsJsonAsync("/api/v1/config/export", new { types = _plansOnly }, Ct);
        exported.StatusCode.ShouldBe(HttpStatusCode.OK, source.Problems());
        exported.Content.Headers.ContentType!.MediaType.ShouldBe("application/zip");
        // The drawing as a node that cleans less would send it: this one cleans it, and must still find it the second time.
        var upload = await UploadAsync(here, WithDrawing(await exported.Content.ReadAsByteArrayAsync(Ct), drawing.Value,
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"5\" height=\"5\"><script>1</script><rect width=\"5\" height=\"5\"/></svg>"));

        Task<long> StoredAsync() => target.ScalarAsync<long>("SELECT count(*) FROM wp_files.files WHERE category <> 'config.import'", Ct);
        var preview = await ImportAsync(here, upload, dryRun: true);
        preview.GetProperty("files").GetInt32().ShouldBe(2, preview.ToString());
        (await StoredAsync()).ShouldBe(0);
        (await target.ScalarAsync<long>("SELECT count(*) FROM wp_files.blobs", Ct)).ShouldBe(1, "the upload itself");

        var report = await ImportAsync(here, upload, dryRun: false);
        (await StoredAsync()).ShouldBe(2);
        (await target.ScalarAsync<long>("SELECT count(*) FROM wp_files.file_refs WHERE entity_type = 'draft'", Ct)).ShouldBe(2);
        var draft = (await target.Services.GetRequiredService<IDraftService>().GetAsync(DraftId.From(report.GetProperty("draft").GetGuid()), _alice, Ct)).Value;
        draft.Problems.ShouldBeEmpty();
        (await TryPublishAsync(target, draft)).IsSuccess.ShouldBeTrue(target.Problems());
        var content = draft.Entries.ShouldHaveSingleItem().Content!.Value;
        content.GetProperty("id").GetGuid().ShouldNotBe(plan);
        var background = content.GetProperty("canvas").GetProperty("background").GetProperty("file").GetGuid();
        background.ShouldNotBe(tiles);
        using var tile = await here.GetAsync($"/api/v1/synoptics/tiles/{background}/0/0/0.png", Ct);
        tile.StatusCode.ShouldBe(HttpStatusCode.OK, target.Problems());
        (await tile.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(await there.GetByteArrayAsync($"/api/v1/synoptics/tiles/{tiles}/0/0/0.png", Ct));

        // Again: the files are there. A draft nobody wants gives its references back, and the collector looks at files without any.
        var again = await ImportAsync(here, upload, dryRun: false);
        again.GetProperty("files").GetInt32().ShouldBe(0);
        (await StoredAsync()).ShouldBe(2);
        (await target.ScalarAsync<long>("SELECT count(*) FROM wp_files.files WHERE content_type = 'image/svg+xml'", Ct)).ShouldBe(1);
        (await target.Services.GetRequiredService<IDraftService>().DiscardAsync(DraftId.From(again.GetProperty("draft").GetGuid()), _alice, Ct)).IsSuccess.ShouldBeTrue();
        (await target.ScalarAsync<long>("SELECT count(*) FROM wp_files.file_refs WHERE entity_type = 'draft'", Ct)).ShouldBe(0);
    }

    [Fact]
    [Trait("spec", "SYN")]
    public async Task CFG_I_037_A_symbol_of_the_site_goes_with_its_plan_there_and_back()
    {
        await using var source = await StartAsync("cfg-i037a", [], services => services.AddSingleton<ISights, SeesAll>(), new FilesModule(), new SynopticsModule());
        await using var target = await StartAsync("cfg-i037b", [], services => services.AddSingleton<ISights, SeesAll>(), new FilesModule(), new SynopticsModule());
        using var there = new HttpClient { BaseAddress = source.BaseAddress }.WithToken(TestApi.UserToken(_alice, administrator: true));
        using var here = new HttpClient { BaseAddress = target.BaseAddress }.WithToken(TestApi.UserToken(_alice, administrator: true));
        const string Pump = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"5\" height=\"5\"><circle r=\"5\"/></svg>";
        var symbol = (await source.Services.GetRequiredService<IFileStore>().PutAsync(
            new NewFile("pump.svg", "image/svg+xml", "synoptic.symbol", _alice, null), new MemoryStream(Encoding.UTF8.GetBytes(Pump)), Ct)).Value.Id.Value;
        var (plan, layer) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await PublishAsync(source, ("synoptics.document", plan, EntryOperation.Create, $$$"""
            {"schemaVersion":1,"id":"{{{plan}}}","kind":"plan","name":{"en":"Ground floor"},"canvas":{"width":10,"height":10},
             "layers":[{"id":"{{{layer}}}","name":{"en":"Devices"}}],
             "elements":[{"id":"{{{Guid.CreateVersion7()}}}","type":"image","layer":"{{{layer}}}","file":"{{{symbol}}}","x":0,"y":0,"w":5,"h":5}]}
            """));
        var zip = await ExportPlansAsync(there);

        // What the bundle says is a symbol is taken with the checks of a symbol: its types, its size, its script taken out.
        var large = Pump.Replace("<circle", $"<!--{new string('x', 1024 * 1024)}--><circle", StringComparison.Ordinal);
        foreach (var (drawing, reason) in new[] { ("%PDF-1.4 no drawing", "type"), (large, "size") })
        {
            var bad = await UploadAsync(here, WithDrawing(zip, symbol, drawing));
            using var refused = await here.PostAsJsonAsync("/api/v1/config/import", new { file = bad, mode = "otherSite" }, Ct);
            refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
            var said = await refused.Content.ReadAsStringAsync(Ct);
            said.ShouldContain(ConfigurationErrors.ImportFileRefused);
            said.ShouldContain($"\"{reason}\"");
        }

        var scripted = Pump.Replace("<circle", "<script>alert(1)</script><circle onclick=\"alert(1)\"", StringComparison.Ordinal);
        var report = await ImportAsync(here, await UploadAsync(here, WithDrawing(zip, symbol, scripted)), dryRun: false);
        report.GetProperty("files").GetInt32().ShouldBe(1, report.ToString());
        var draft = (await target.Services.GetRequiredService<IDraftService>().GetAsync(DraftId.From(report.GetProperty("draft").GetGuid()), _alice, Ct)).Value;
        draft.Problems.ShouldBeEmpty();
        (await TryPublishAsync(target, draft)).IsSuccess.ShouldBeTrue(target.Problems());
        var symbols = await here.GetFromJsonAsync<JsonElement>("/api/v1/synoptics/symbols", Ct);
        var site = symbols.GetProperty("site").EnumerateArray().ShouldHaveSingleItem().GetProperty("file").GetGuid();
        draft.Entries.ShouldHaveSingleItem().Content!.Value.GetProperty("elements")[0].GetProperty("file").GetGuid().ShouldBe(site);
        var clean = await here.GetStringAsync($"/api/v1/files/{site}/content", Ct);
        clean.ShouldContain("circle");
        clean.ShouldNotContain("alert");

        // Back to where it came from: another plan, with the symbol that is there.
        var back = await ImportAsync(there, await UploadAsync(there, await ExportPlansAsync(here)), dryRun: false);
        (back.GetProperty("creates").GetInt32(), back.GetProperty("files").GetInt32()).ShouldBe((1, 0), back.ToString());
    }

    private static async Task<byte[]> ExportPlansAsync(HttpClient client)
    {
        using var exported = await client.PostAsJsonAsync("/api/v1/config/export", new { types = _plansOnly }, Ct);
        exported.Content.Headers.ContentType!.MediaType.ShouldBe("application/zip", await exported.Content.ReadAsStringAsync(Ct));
        return await exported.Content.ReadAsByteArrayAsync(Ct);
    }

    [Fact]
    public async Task CFG_I_035_A_draft_that_must_have_a_file_is_not_written_without_it()
    {
        await using var node = await StartAsync("cfg-i035", [], services => services.AddSingleton<ISights, SeesAll>(), new FilesModule(), new SynopticsModule());
        var files = node.Services.GetRequiredService<IFileStore>();
        var picture = (await files.PutAsync(new NewFile("floor.png", "image/png", "synoptic.plan", _alice, null), new MemoryStream(OnePixel()), Ct)).Value.Id;
        var drafts = node.Services.GetRequiredService<DraftService>();
        var draft = (await drafts.CreateAsync(Watchpoint.Kernel.Text.LocalizedName.Of("Import"), _alice, Ct)).Value;
        var plan = Guid.CreateVersion7();
        var entry = new EntryRequest(new ConfigObjectRef("synoptics.document", plan), EntryOperation.Create, null, JsonDocument.Parse($$$"""
            {"schemaVersion":1,"id":"{{{plan}}}","kind":"plan","name":{"en":"Ground floor"},"canvas":{"width":1,"height":1,"background":{"file":"{{{picture.Value}}}","kind":"image"}},
             "layers":[{"id":"{{{Guid.CreateVersion7()}}}","name":{"en":"Devices"}}],"elements":[]}
            """).RootElement);
        (await files.DeleteAsync(picture, "test", Ct)).IsSuccess.ShouldBeTrue();

        var refused = await drafts.AddEntriesAsync(draft.Id, _alice, draft.Version, [entry], validate: true, Ct, [picture.Value]);

        refused.Error.Code.Value.ShouldBe(ConfigurationErrors.ImportFileGone);
        var stored = (await drafts.GetAsync(draft.Id, _alice, Ct)).Value;
        stored.Version.ShouldBe(draft.Version);
        stored.Entries.ShouldBeEmpty();
    }

    /// <summary>The ZIP with other bytes for one file, and the list to match.</summary>
    private static byte[] WithDrawing(byte[] zip, Guid file, string drawing)
    {
        var bytes = Encoding.UTF8.GetBytes(drawing);
        using var target = new MemoryStream();
        target.Write(zip);
        using (var archive = new ZipArchive(target, ZipArchiveMode.Update, leaveOpen: true))
        {
            JsonNode bundle;
            using (var read = archive.GetEntry("bundle.json")!.Open())
            {
                bundle = JsonNode.Parse(read)!;
            }

            var listed = bundle["files"]!.AsArray().Single(f => f!["id"]!.GetValue<Guid>() == file)!;
            listed["size"] = bytes.Length;
            listed["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes));
            Replace(archive, "bundle.json", Encoding.UTF8.GetBytes(bundle.ToJsonString()));
            Replace(archive, "files/" + file, bytes);
        }

        return target.ToArray();

        static void Replace(ZipArchive archive, string name, byte[] content)
        {
            archive.GetEntry(name)!.Delete();
            using var write = archive.CreateEntry(name).Open();
            write.Write(content);
        }
    }

    private static async Task<Guid> TilesAsync(HttpClient client, FileId picture)
    {
        var accepted = await client.PostAsJsonAsync("/api/v1/synoptics/backgrounds", new { fileId = picture.Value }, Ct);
        accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        JsonElement job = default;
        await Eventually.UntilAsync(async () =>
        {
            job = await client.GetFromJsonAsync<JsonElement>(accepted.Headers.Location!, Ct);
            return job.GetProperty("status").GetString() != "running";
        }, ct: Ct);
        return job.GetProperty("result").GetProperty("file").GetGuid();
    }

    private static async Task<Guid> UploadAsync(HttpClient client, byte[] zip)
    {
        using var part = new ByteArrayContent(zip);
        part.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        using var form = new MultipartFormDataContent { { part, "file", "watchpoint-config.zip" } };
        using var answer = await client.PostAsync("/api/v1/files?category=config.import", form, Ct);
        answer.StatusCode.ShouldBe(HttpStatusCode.Created, await answer.Content.ReadAsStringAsync(Ct));
        return (await answer.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> ImportAsync(HttpClient client, Guid file, bool dryRun)
    {
        using var answer = await client.PostAsJsonAsync("/api/v1/config/import", new { file, mode = "otherSite", dryRun }, Ct);
        answer.StatusCode.ShouldBe(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync(Ct));
        return await answer.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }
}
