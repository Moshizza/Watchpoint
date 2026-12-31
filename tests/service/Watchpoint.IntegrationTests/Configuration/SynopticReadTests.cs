using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.IntegrationTests.Rights;
using Watchpoint.IntegrationTests.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Copy;
using Watchpoint.Rights.Internal.Evaluation;
using RegistryChangeContext = Watchpoint.Registry.Contracts.ChangeContext;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

public sealed partial class SynopticConfigIntegrationTests
{
    [Fact]
    [Trait("spec", "SYN")]
    public async Task SYN_I_002_A_user_with_one_door_reads_over_http_the_plans_of_that_door_and_nothing_else_of_them()
    {
        var users = new RightsCopyIntegrationTests.TestDirectory();
        var admin = users.Add("admin", admin: true);
        var guard = users.Add("guard");
        var nobody = users.Add("nobody");
        await using var node = await StartAsync("syn-i002", [], services =>
        {
            services.TryAddSingleton<IRightsUserLookup>(users);
            services.TryAddSingleton<ICopyDirectory>(users);
            services.TryAddSingleton<IUserBulkActions, RightsCopyIntegrationTests.NoBulkActions>();
        }, new RightsModule(), new FilesModule(), new SynopticsModule());

        var buildingA = LocationId.New();
        var buildingB = LocationId.New();
        var server = ServerId.New();
        var doorA = DeviceId.New();
        var doorB = DeviceId.New();
        Device Door(DeviceId id, LocationId at, string native) => new(id, new TypeRef(TypeId.FromTrusted("ac.door"), SemVersion.Parse("1.0.0").Value), server, null, native,
            LocalizedName.Of(native), native, at, [], new Dictionary<string, WpValue>(), new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(), null, true,
            false, false, default, 0);
        var seeded = await node.Services.GetRequiredService<IRegistryWriter>().ApplyAsync(new RegistryChangeBatch(
        [
            new RegistryChange.UpsertLocation(new Location(buildingA, node.Root, LocalizedName.Of("A"), LocationKind.Building, "", 0, null, null, null, 0, 0)),
            new RegistryChange.UpsertLocation(new Location(buildingB, node.Root, LocalizedName.Of("B"), LocationKind.Building, "", 0, null, null, null, 1, 0)),
            new RegistryChange.UpsertServer(new Server(server, new TypeRef(TypeId.FromTrusted("generic.server"), SemVersion.Parse("1.0.0").Value), ConnectionId.New(),
                null, "srv-1", null, "Server", buildingA, [], new Dictionary<string, WpValue>(), true, false, 0)),
            new RegistryChange.UpsertDevice(Door(doorA, buildingA, "door-a")),
            new RegistryChange.UpsertDevice(Door(doorB, buildingB, "door-b")),
        ]), new RegistryChangeContext(null, "test"), Ct);
        seeded.IsSuccess.ShouldBeTrue(seeded.IsSuccess ? null : seeded.Error.Code.Value);
        await node.Services.GetRequiredService<IGrantStore>().ReplaceAsync(guard,
            [new RightGrant(RightGrantId.New(), guard, PermissionCode.FromTrusted("operate.devices.view"), GrantScope.All with { Everything = false, Devices = [doorA] },
                null, GrantConstraints.None, new GrantSource.Manual(), DateTimeOffset.UtcNow, admin)], Ct);

        var (ours, theirs, layer) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        string Plan(Guid id, string name, LocationId at, params DeviceId[] doors) => JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id,
            kind = "plan",
            name = new { en = name },
            location = at.Value,
            canvas = new { width = 1000, height = 1000 },
            layers = new[] { new { id = layer, name = new { en = "Devices" } } },
            elements = doors.Select((d, i) => new { id = Guid.CreateVersion7(), type = "device", layer, device = d.Value, x = i * 100, y = 100 }),
        });
        await PublishAsync(node, admin, ("synoptics.document", ours, EntryOperation.Create, Plan(ours, "Ground floor", buildingB, doorA, doorB)),
            ("synoptics.document", theirs, EntryOperation.Create, Plan(theirs, "Vault", buildingB, doorB)));

        HttpClient As(UserId user, bool administrator = false) =>
            new HttpClient { BaseAddress = node.BaseAddress }.WithToken(TestApi.UserToken(user, administrator));
        using var limited = As(guard);
        using var whole = As(admin, administrator: true);
        using var none = As(nobody);

        var list = await limited.GetFromJsonAsync<JsonElement>("/api/v1/synoptics", Ct);
        var item = list.GetProperty("items").EnumerateArray().ShouldHaveSingleItem();
        item.GetProperty("id").GetGuid().ShouldBe(ours);
        item.TryGetProperty("location", out var shown).ShouldBeFalse(shown.ToString() + " is a building the guard does not see");
        var text = await limited.GetStringAsync($"/api/v1/synoptics/{ours}", Ct);
        text.ShouldContain(doorA.Value.ToString());
        text.ShouldNotContain(doorB.Value.ToString());
        text.ShouldNotContain(buildingB.Value.ToString());
        (await limited.GetAsync($"/api/v1/synoptics/{theirs}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await limited.GetFromJsonAsync<JsonElement>($"/api/v1/synoptics/for-device/{doorB.Value}", Ct)).GetProperty("items").GetArrayLength().ShouldBe(0);
        (await limited.GetAsync($"/api/v1/synoptics/for-location/{buildingB.Value}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await whole.GetFromJsonAsync<JsonElement>("/api/v1/synoptics", Ct)).GetProperty("items").GetArrayLength().ShouldBe(2);
        (await whole.GetStringAsync($"/api/v1/synoptics/{ours}", Ct)).ShouldContain(doorB.Value.ToString());
        (await none.GetAsync("/api/v1/synoptics", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }
}
