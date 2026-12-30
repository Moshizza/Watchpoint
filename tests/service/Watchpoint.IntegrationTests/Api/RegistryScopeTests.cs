using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Http;
using Xunit;

namespace Watchpoint.IntegrationTests.Api;

/// <summary>
/// A site with a building, a floor, a room nobody is in and another building, and users with rights on parts of it
/// (spec REG §11, RGT §6).
/// </summary>
public sealed class RegistryScopeFixture(PostgresContainerFixture postgres) : ApiNodeFixture(postgres)
{
    private const string Password = "Qv7#mK2!pL9@wZ4r";

    internal Guid Root { get; private set; }

    internal Guid Building { get; } = Guid.CreateVersion7();

    internal Guid Floor { get; } = Guid.CreateVersion7();

    internal Guid SecretRoom { get; } = Guid.CreateVersion7();

    internal Guid EmptyRoom { get; } = Guid.CreateVersion7();

    internal Guid Other { get; } = Guid.CreateVersion7();

    internal Guid Family { get; } = Guid.CreateVersion7();

    internal Guid OtherFamily { get; } = Guid.CreateVersion7();

    internal Guid Tag { get; } = Guid.CreateVersion7();

    internal Guid SecretTag { get; } = Guid.CreateVersion7();

    internal Guid OtherTag { get; } = Guid.CreateVersion7();

    /// <summary>On the floor of the building.</summary>
    internal Guid Seen { get; private set; }

    /// <summary>In the secret room of the building, excluded from the partial user's grant by its tag.</summary>
    internal Guid Denied { get; private set; }

    /// <summary>In the other building, on the other server.</summary>
    internal Guid Elsewhere { get; private set; }

    internal Guid SeenServer { get; private set; }

    internal Guid OtherServer { get; private set; }

    /// <summary>Operator of the building without the secret tag.</summary>
    internal string Partial { get; private set; } = string.Empty;

    /// <summary>Operator of a tag no device has.</summary>
    internal string Nothing { get; private set; } = string.Empty;

    /// <summary>Operator of the room without devices.</summary>
    internal string Empty { get; private set; } = string.Empty;

    /// <summary>Configuration rights only.</summary>
    internal string Configurator { get; private set; } = string.Empty;

    /// <summary>The partial user's grant and a configuration right.</summary>
    internal string Both { get; private set; } = string.Empty;

    /// <summary>No right at all.</summary>
    internal string Stranger { get; private set; } = string.Empty;

    /// <summary>Operator of the one device of the child server.</summary>
    internal string OfTheChild { get; private set; } = string.Empty;

    protected override void Configure(Dictionary<string, JsonNode> sections)
    {
        var identity = (JsonObject)sections["Identity"];
        identity["SignInRatePerIp"] = 1000;
        identity["SignInRatePerLogin"] = 1000;
    }

    protected override async Task AfterReadyAsync(HttpClient admin, CancellationToken ct)
    {
        var tree = JsonNode.Parse(await admin.GetStringAsync("api/v1/locations", ct))!["items"]!.AsArray();
        Root = tree.First(l => l!["parentId"] is null)!["id"]!.GetValue<Guid>();
        var devices = JsonNode.Parse(await admin.GetStringAsync("api/v1/devices?limit=200", ct))!["items"]!.AsArray();
        // The simulator has a server with a child: a device of the parent does not show the child, the other way round it does.
        var servers = JsonNode.Parse(await admin.GetStringAsync("api/v1/servers", ct))!["items"]!.AsArray();
        var child = servers.Single(s => s!["parentId"] is not null)!;
        (SeenServer, OtherServer) = (child["parentId"]!.GetValue<Guid>(), child["id"]!.GetValue<Guid>());
        var seen = devices.Where(d => d!["serverId"]!.GetValue<Guid>() == SeenServer).Select(d => d!["id"]!.GetValue<Guid>()).ToList();
        (Seen, Denied) = (seen[0], seen[1]);
        Elsewhere = devices.First(d => d!["serverId"]!.GetValue<Guid>() == OtherServer)!["id"]!.GetValue<Guid>();

        object Location(Guid id, Guid parent, string name, string kind) => new
        {
            op = "upsertLocation",
            location = new { id, parentId = parent, name = new { @default = name }, kind, path = string.Empty, depth = 0, sortOrder = 0, version = 0 },
        };
        object TagFamily(Guid id, string key) => new
        {
            op = "upsertTagFamily",
            family = new { id, key, name = new { @default = key }, cardinality = "zeroOrMore", version = 0 },
        };
        object NewTag(Guid id, Guid family, string key) => new { op = "upsertTag", tag = new { id, familyId = family, key, name = new { @default = key }, version = 0 } };
        object Move(Guid id, Guid location, Guid tag) => new { op = "patchDevice", id, patch = new { locationId = location, tags = new[] { tag } } };

        using var batch = await admin.PostAsJsonAsync("api/v1/registry/batch", new
        {
            changes = new[]
            {
                Location(Building, Root, "Scope building", "building"), Location(Floor, Building, "Scope floor", "floor"),
                Location(SecretRoom, Floor, "Scope secret room", "room"), Location(EmptyRoom, Root, "Scope empty room", "room"),
                Location(Other, Root, "Scope other", "building"), TagFamily(Family, "scope"), TagFamily(OtherFamily, "scope-other"),
                NewTag(Tag, Family, "seen"), NewTag(SecretTag, OtherFamily, "secret"), NewTag(OtherTag, OtherFamily, "other"),
                Move(Seen, Floor, Tag), Move(Denied, SecretRoom, SecretTag), Move(Elsewhere, Other, OtherTag),
            },
        }, ct);
        batch.IsSuccessStatusCode.ShouldBeTrue(await batch.Content.ReadAsStringAsync(ct));

        object part = new { permission = "operate.devices.view", scope = new { locations = new[] { Building }, tagsExclude = new[] { SecretTag } } };
        object configuration = new { permission = "config.registry.view", scope = new { everything = true } };
        Partial = await UserAsync(admin, "scope-partial", [part], ct);
        Nothing = await UserAsync(admin, "scope-nothing", [new { permission = "operate.devices.view", scope = new { locations = new[] { Building }, tagsAny = new[] { OtherTag } } }], ct);
        Empty = await UserAsync(admin, "scope-empty", [new { permission = "operate.devices.view", scope = new { locations = new[] { EmptyRoom } } }], ct);
        Configurator = await UserAsync(admin, "scope-configurator", [configuration], ct);
        Both = await UserAsync(admin, "scope-both", [part, configuration], ct);
        Stranger = await UserAsync(admin, "scope-stranger", [], ct);
        OfTheChild = await UserAsync(admin, "scope-child", [new { permission = "operate.devices.view", scope = new { devices = new[] { Elsewhere } } }], ct);
    }

    private async Task<string> UserAsync(HttpClient admin, string login, object[] grants, CancellationToken ct)
    {
        using var created = await admin.PostAsJsonAsync("api/v1/users", new { login, displayName = login, password = Password }, ct);
        var body = await created.Content.ReadAsStringAsync(ct);
        var id = JsonNode.Parse(body)!["id"]?.GetValue<Guid>() ?? throw new InvalidOperationException(body);
        using var put = await admin.PutVersionedAsync($"api/v1/users/{id}/grants", 0, new { grants }, ct);
        put.IsSuccessStatusCode.ShouldBeTrue(await put.Content.ReadAsStringAsync(ct));
        using var anonymous = Client();
        using var signed = await anonymous.PostAsJsonAsync("api/v1/auth/sign-in",
            new { login, password = Password, clientKind = "web", clientInstanceId = "scope-" + Guid.NewGuid().ToString("N") }, ct);
        var tokens = JsonNode.Parse(await signed.Content.ReadAsStringAsync(ct))!;
        return tokens["accessToken"]?.GetValue<string>() ?? throw new InvalidOperationException(tokens.ToJsonString());
    }
}

[Trait("layer", "I")]
[Trait("spec", "REG")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class RegistryScopeTests(RegistryScopeFixture node) : IClassFixture<RegistryScopeFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task REG_I_014_Reads_of_a_user_with_rights_on_a_part()
    {
        // The path to the visible device; the room holding only the excluded device is not there.
        (await IdsAsync(node.Partial, "locations")).ShouldBe([node.Root, node.Building, node.Floor], ignoreOrder: true);
        (await IdsAsync(node.Partial, "servers")).ShouldBe([node.SeenServer]);
        (await IdsAsync(node.OfTheChild, "servers")).ShouldBe([node.SeenServer, node.OtherServer], ignoreOrder: true);
        (await IdsAsync(node.Partial, "tags")).ShouldBe([node.Tag]);
        (await IdsAsync(node.Partial, "tag-families")).ShouldBe([node.Family]);
        (await IdsAsync(node.Partial, $"servers?location={node.Other}")).ShouldBeEmpty();
        await StatusAsync(node.Partial, $"locations/{node.Floor}", HttpStatusCode.OK);
        await StatusAsync(node.Partial, $"servers/{node.SeenServer}", HttpStatusCode.OK);
        await StatusAsync(node.Partial, $"devices/{node.Seen}/children", HttpStatusCode.OK);
        await StatusAsync(node.Partial, $"devices/{node.Seen}/links", HttpStatusCode.OK);
    }

    [Fact]
    public async Task REG_I_015_What_is_not_visible_answers_like_what_does_not_exist()
    {
        var absent = Guid.CreateVersion7();
        foreach (var (hidden, path) in new[]
                 {
                     (node.SecretRoom, "locations/{0}"), (node.Other, "locations/{0}"), (node.OtherServer, "servers/{0}"),
                     (node.Denied, "devices/{0}"), (node.Denied, "devices/{0}/children"), (node.Elsewhere, "devices/{0}/links"),
                 })
        {
            var unknown = await StatusAsync(node.Partial, string.Format(System.Globalization.CultureInfo.InvariantCulture, path, absent), HttpStatusCode.NotFound);
            var refused = await StatusAsync(node.Partial, string.Format(System.Globalization.CultureInfo.InvariantCulture, path, hidden), HttpStatusCode.NotFound);
            refused["code"]!.GetValue<string>().ShouldBe(unknown["code"]!.GetValue<string>(), path);
        }
    }

    [Fact]
    public async Task REG_I_016_Nothing_visible_and_an_empty_room()
    {
        foreach (var list in new[] { "locations", "servers", "tags", "tag-families" })
        {
            (await IdsAsync(node.Nothing, list)).ShouldBeEmpty(list);
        }

        await StatusAsync(node.Nothing, $"locations/{node.Root}", HttpStatusCode.NotFound);
        (await IdsAsync(node.Empty, "locations")).ShouldBe([node.Root, node.EmptyRoom], ignoreOrder: true);
        (await IdsAsync(node.Empty, "servers")).ShouldBeEmpty();
    }

    [Fact]
    public async Task REG_I_017_Whole_lists_only_in_the_configuration_view()
    {
        using var admin = node.Client(node.AdminToken);
        foreach (var list in new[] { "locations", "servers", "tags", "tag-families" })
        {
            var all = await IdsAsync(node.AdminToken, list);
            (await IdsAsync(node.Configurator, list)).ShouldBeEmpty(list);
            (await IdsAsync(node.Configurator, list + "?view=configuration")).ShouldBe(all, list);
            (await IdsAsync(node.Both, list)).ShouldBe(await IdsAsync(node.Partial, list), list);
            (await IdsAsync(node.Both, list + "?view=configuration")).ShouldBe(all, list);
            await StatusAsync(node.Partial, list + "?view=configuration", HttpStatusCode.Forbidden);
            await StatusAsync(node.Stranger, list, HttpStatusCode.Forbidden);
            await StatusAsync(node.AdminToken, list + "?view=everything", HttpStatusCode.BadRequest);
        }

        await StatusAsync(node.Configurator, $"locations/{node.Other}?view=configuration", HttpStatusCode.OK);
        await StatusAsync(node.Configurator, $"servers/{node.OtherServer}?view=configuration", HttpStatusCode.OK);
        await StatusAsync(node.Configurator, $"devices/{node.Elsewhere}/links?view=configuration", HttpStatusCode.OK);
        await StatusAsync(node.Configurator, $"devices/{node.Elsewhere}/children?view=configuration", HttpStatusCode.OK);
    }

    [Fact]
    public async Task REG_I_018_Links_and_their_ends()
    {
        using var admin = node.Client(node.AdminToken);
        var link = new { id = Guid.CreateVersion7(), from = node.Seen, to = node.Elsewhere, kind = "cameraViews", version = 0 };
        using var added = await admin.PostAsJsonAsync("api/v1/registry/batch", new { changes = new[] { new { op = "upsertLink", link } } }, Ct);
        added.IsSuccessStatusCode.ShouldBeTrue(await added.Content.ReadAsStringAsync(Ct));

        (await IdsAsync(node.AdminToken, $"devices/{node.Seen}/links")).Count.ShouldBe(1);
        (await IdsAsync(node.Partial, $"devices/{node.Seen}/links")).ShouldBeEmpty();
        (await IdsAsync(node.Configurator, $"devices/{node.Seen}/links?view=configuration")).Count.ShouldBe(1);
    }

    [Fact]
    public async Task REG_I_020_Custom_fields_and_geometry_of_a_device()
    {
        using var admin = node.Client(node.AdminToken);
        var state = Guid.CreateVersion7();
        var owner = Guid.CreateVersion7();
        object Define(Guid id, string key, string kind, string[]? options) => new
        {
            op = "upsertCustomField",
            definition = new { id, target = "device", key, label = new { @default = key }, kind, required = true, options, version = 0 },
        };
        async Task<HttpStatusCode> ApplyAsync(params object[] changes)
        {
            using var applied = await admin.PostAsJsonAsync("api/v1/registry/batch", new { changes }, Ct);
            return applied.StatusCode;
        }

        async Task<(HttpStatusCode Status, JsonNode Body)> PatchAsync(object patch)
        {
            var version = (await StatusAsync(node.AdminToken, $"devices/{node.Seen}", HttpStatusCode.OK))["version"]!.GetValue<long>();
            using var request = new HttpRequestMessage(HttpMethod.Patch, $"api/v1/devices/{node.Seen}") { Content = JsonContent.Create(patch) };
            request.Headers.TryAddWithoutValidation("If-Match", $"\"{version}\"");
            using var response = await admin.SendAsync(request, Ct);
            return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!);
        }

        (await ApplyAsync(Define(state, "state", "enum", ["good", "bad"]), Define(owner, "owner", "string", null))).ShouldBe(HttpStatusCode.OK);
        foreach (var token in new[] { node.AdminToken, node.Partial, node.Configurator })
        {
            (await IdsAsync(token, "custom-fields?target=device")).ShouldBe([owner, state]);
        }

        (await IdsAsync(node.AdminToken, "custom-fields?target=server")).ShouldBeEmpty();
        (await StatusAsync(node.AdminToken, "custom-fields", HttpStatusCode.OK))["items"]![1]!["options"]!.AsArray().Select(o => o!.GetValue<string>()).ShouldBe(["good", "bad"]);
        await StatusAsync(node.AdminToken, "custom-fields?target=planet", HttpStatusCode.BadRequest);
        await StatusAsync(node.Stranger, "custom-fields", HttpStatusCode.Forbidden);

        var (status, body) = await PatchAsync(new
        {
            customFields = new { state = new { k = "str", v = "good" }, owner = new { k = "str", v = "Security" } },
            geometry = new { latitude = 48.85, longitude = 2.35, azimuth = 90 },
        });
        status.ShouldBe(HttpStatusCode.OK, body.ToJsonString());
        body["customFields"]!["state"]!["v"]!.GetValue<string>().ShouldBe("good");
        body["geometry"]!["azimuth"]!.GetValue<double>().ShouldBe(90);

        (status, body) = await PatchAsync(new { customFields = new { state = new { k = "str", v = "new" } } });
        status.ShouldBe(HttpStatusCode.BadRequest, body.ToJsonString());
        body.ToJsonString().ShouldContain("\"/customFields/state\"");
        (await ApplyAsync(Define(state, "state", "enum", ["bad"]))).ShouldBe(HttpStatusCode.Conflict);
        (await ApplyAsync(new { op = "deleteCustomField", id = state })).ShouldBe(HttpStatusCode.OK);
        body = await StatusAsync(node.Partial, $"devices/{node.Seen}", HttpStatusCode.OK);
        body["customFields"]!.AsObject().Select(f => f.Key).ShouldBe(["owner"]);
        body["geometry"]!["latitude"]!.GetValue<double>().ShouldBe(48.85);
        (await ApplyAsync(new { op = "deleteCustomField", id = owner })).ShouldBe(HttpStatusCode.OK);
    }

    // Every GET of the registry with the rule that limits it: a new one must be added here, and tested above.
    private static readonly Dictionary<string, string> _rules = new(StringComparer.Ordinal)
    {
        ["/api/v1/site"] = "the same for everyone who sees devices",
        ["/api/v1/locations"] = "covered or holding a visible device, and the way there",
        ["/api/v1/locations/{id}"] = "covered or holding a visible device, and the way there",
        ["/api/v1/tags"] = "of a visible device",
        ["/api/v1/tag-families"] = "of a visible tag",
        ["/api/v1/custom-fields"] = "definitions, no values: the same for everyone who sees devices or configures",
        ["/api/v1/servers"] = "of a visible device, and its parents",
        ["/api/v1/servers/{id}"] = "of a visible device, and its parents",
        ["/api/v1/devices"] = "visible devices",
        ["/api/v1/devices/{id}"] = "visible devices",
        ["/api/v1/devices/{id}/children"] = "visible parent, visible children",
        ["/api/v1/devices/{id}/links"] = "both ends visible",
        ["/api/v1/connections/{id}/discovered"] = "configuration data: config.integrations.view",
        ["/api/v1/connections/{id}/discovered/counts"] = "configuration data: config.integrations.view",
    };

    [Fact]
    public async Task REG_I_019_Every_registry_read_states_its_rule()
    {
        var document = JsonNode.Parse(await Watchpoint.Host.OpenApiExport.GenerateAsync(Ct))!;
        string[] tags = ["Site", "Locations", "Tags", "CustomFields", "Servers", "Devices", "Discovered", "Registry"];
        var reads = document["paths"]!.AsObject()
            .Where(p => p.Value!["get"] is { } get && get["tags"]!.AsArray().Any(t => tags.Contains(t!.GetValue<string>())))
            .Select(p => p.Key.TrimEnd('/'))
            .Where(p => !p.EndsWith("/commands", StringComparison.Ordinal));

        reads.ShouldBe(_rules.Keys, ignoreOrder: true);
        await StatusAsync(node.Partial, $"connections/{Guid.CreateVersion7()}/discovered", HttpStatusCode.Forbidden);
        await StatusAsync(node.Partial, $"connections/{Guid.CreateVersion7()}/discovered/counts", HttpStatusCode.Forbidden);
    }

    private async Task<List<Guid>> IdsAsync(string token, string path) =>
        [.. (await StatusAsync(token, path, HttpStatusCode.OK))["items"]!.AsArray().Select(i => i!["id"]!.GetValue<Guid>())];

    private async Task<JsonNode> StatusAsync(string token, string path, HttpStatusCode status)
    {
        using var client = node.Client(token);
        using var response = await client.GetAsync("api/v1/" + path, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(status, path + " " + body);
        return JsonNode.Parse(body)!;
    }
}
