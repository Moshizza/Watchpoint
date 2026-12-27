using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Cluster;

/// <summary>A file outlives the node that took it (spec FIL §8, CLU §10), with whole nodes.</summary>
[Trait("layer", "I")]
[Trait("spec", "CLU")]
[Collection(SerialHostProcesses.Name)]
public sealed class FileAfterFailoverTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_I_034_A_file_uploaded_on_one_node_is_there_on_the_other_after_the_first_one_died()
    {
        await using var site = await ClusterSite.StartAsync(postgres, "i034", new SimulatorSettings(Profile: SiteProfile.Custom, Doors: 1, Activity: SiteActivity.Calm), connects: false);
        var a = await site.StartNodeAsync("a", 0);
        var b = await site.StartNodeAsync("b", 1);
        var picture = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC");
        using var part = new ByteArrayContent(picture);
        part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        using var form = new MultipartFormDataContent { { part, "file", "plan.png" } };
        using var uploaded = await a.Http.PostAsync("api/v1/files?category=synoptic.plan", form, Ct);
        uploaded.StatusCode.ShouldBe(HttpStatusCode.Created, await uploaded.Content.ReadAsStringAsync(Ct));
        var id = JsonNode.Parse(await uploaded.Content.ReadAsStringAsync(Ct))!["id"]!.GetValue<Guid>();

        // Nobody reads it on the other node: the copy is there by itself.
        var watch = Stopwatch.StartNew();
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(picture));
        await Eventually.UntilAsync(() => Directory.EnumerateFiles(b.Data, sha256, SearchOption.AllDirectories).Any(), TimeSpan.FromSeconds(60), "the copy", ct: Ct);
        TestContext.Current.TestOutputHelper!.WriteLine($"The copy was there after {watch.Elapsed.TotalSeconds:0.0} s.");
        await a.Host.KillHostOnlyAsync(Ct);

        using var read = await b.Http.GetAsync($"api/v1/files/{id}/content", Ct);
        read.StatusCode.ShouldBe(HttpStatusCode.OK, await read.Content.ReadAsStringAsync(Ct));
        (await read.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(picture);
    }
}
