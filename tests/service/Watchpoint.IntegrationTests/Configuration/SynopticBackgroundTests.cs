using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.IntegrationTests.Testing;
using Watchpoint.Synoptics.Internal.Reading;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

public sealed partial class ModuleConfigIntegrationTests
{
    private static byte[] OnePixel()
    {
        using var bitmap = new SkiaSharp.SKBitmap(1, 1);
        using var data = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [Fact]
    [Trait("spec", "SYN")]
    public async Task SYN_I_003_An_upload_becomes_tiles_by_a_job_and_the_published_plan_serves_them_over_http()
    {
        await using var node = await StartAsync("syn-i003", [], services => services.AddSingleton<ISights, SeesAll>(), new FilesModule(), new SynopticsModule());
        var files = node.Services.GetRequiredService<IFileStore>();
        var picture = (await files.PutAsync(new NewFile("floor.png", "image/png", "synoptic.plan", _alice, null), new MemoryStream(OnePixel()), Ct)).Value;
        var symbol = (await files.PutAsync(new NewFile("pump.png", "image/png", "synoptic.symbol", _alice, null), new MemoryStream(OnePixel()), Ct)).Value;
        using var client = new HttpClient { BaseAddress = node.BaseAddress }.WithToken(TestApi.UserToken(_alice, administrator: true));

        var accepted = await client.PostAsJsonAsync("/api/v1/synoptics/backgrounds", new { fileId = picture.Id.Value }, Ct);

        accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted, await accepted.Content.ReadAsStringAsync(Ct));
        var location = accepted.Headers.Location!;
        JsonElement job = default;
        await Eventually.UntilAsync(async () =>
        {
            job = await client.GetFromJsonAsync<JsonElement>(location, Ct);
            return job.GetProperty("status").GetString() != "running";
        }, ct: Ct);
        job.GetProperty("status").GetString().ShouldBe("succeeded", job.ToString() + Environment.NewLine + node.Problems());
        var tiles = job.GetProperty("result").GetProperty("file").GetGuid();

        var plan = Guid.CreateVersion7();
        var layer = Guid.CreateVersion7();
        await PublishAsync(node, ("synoptics.document", plan, EntryOperation.Create, $$$"""
            {"schemaVersion":1,"id":"{{{plan}}}","kind":"plan","name":{"en":"Ground floor"},
             "canvas":{"width":1,"height":1,"background":{"file":"{{{tiles}}}","kind":"tiles"}},
             "layers":[{"id":"{{{layer}}}","name":{"en":"Devices"}}],"elements":[]}
            """));

        var pyramid = await client.GetFromJsonAsync<JsonElement>($"/api/v1/synoptics/tiles/{tiles}", Ct);
        pyramid.GetProperty("levels").GetInt32().ShouldBe(1);
        using var tile = await client.GetAsync($"/api/v1/synoptics/tiles/{tiles}/0/0/0.png", Ct);
        tile.StatusCode.ShouldBe(HttpStatusCode.OK);
        tile.Content.Headers.ContentType!.MediaType.ShouldBe("image/png");
        tile.Headers.CacheControl!.ToString().ShouldBe("max-age=31536000, private, immutable");
        tile.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
        (await client.GetAsync($"/api/v1/synoptics/tiles/{tiles}/0/1/0.png", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        using var thumbnail = await client.GetAsync($"/api/v1/synoptics/{plan}/thumbnail", Ct);
        thumbnail.StatusCode.ShouldBe(HttpStatusCode.OK);
        thumbnail.Headers.CacheControl!.ToString().ShouldBe("no-cache, private");
        var symbols = await client.GetFromJsonAsync<JsonElement>("/api/v1/synoptics/symbols", Ct);
        symbols.GetProperty("site").EnumerateArray().ShouldHaveSingleItem().GetProperty("file").GetGuid().ShouldBe(symbol.Id.Value);
        symbols.GetProperty("types").GetArrayLength().ShouldBeGreaterThan(0);
    }
}
