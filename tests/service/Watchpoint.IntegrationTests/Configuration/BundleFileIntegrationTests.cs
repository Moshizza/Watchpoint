using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.IntegrationTests.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Synoptics.Internal.Reading;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

public sealed partial class ModuleConfigIntegrationTests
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
        var upload = await UploadAsync(here, await exported.Content.ReadAsByteArrayAsync(Ct));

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
        (await target.Services.GetRequiredService<IDraftService>().DiscardAsync(DraftId.From(again.GetProperty("draft").GetGuid()), _alice, Ct)).IsSuccess.ShouldBeTrue();
        (await target.ScalarAsync<long>("SELECT count(*) FROM wp_files.file_refs WHERE entity_type = 'draft'", Ct)).ShouldBe(0);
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
