using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.SignalR.Client;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Live;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;
using static Watchpoint.ContractTests.Ingest;

namespace Watchpoint.ContractTests.Api;

/// <summary>API ↔ IDN, MOD, REG, STA, IRT (integration matrix §2.11): the REST API and the live hub on a seeded node.</summary>
[Trait("layer", "C")]
[Trait("spec", "API")]
public sealed partial class ApiContractTests(PostgresContainerFixture postgres)
{
    private static readonly PropertyPath _position = PropertyPath.FromTrusted("doorPosition.position");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task X_API_IDN_C_001_IDN_tokens_are_accepted_and_a_revoked_session_is_refused_within_a_second()
    {
        await using var node = await StartAsync(nameof(X_API_IDN_C_001_IDN_tokens_are_accepted_and_a_revoked_session_is_refused_within_a_second));
        // Signed in and refreshed through IDN; the rotated pair is the one in use.
        var instance = "contract-" + Guid.NewGuid().ToString("N");
        using var anonymous = node.Http();
        var signIn = JsonNode.Parse(await (await anonymous.PostAsJsonAsync("api/v1/auth/sign-in",
            new { login = ContractNode.AdminLogin, password = ContractNode.AdminPassword, clientKind = "mobile", clientInstanceId = instance }, Ct)).Content.ReadAsStringAsync(Ct))!;
        var refreshed = await anonymous.PostAsJsonAsync("api/v1/auth/refresh",
            new { refreshToken = signIn["refreshToken"]!.GetValue<string>(), clientKind = "mobile", clientInstanceId = instance }, Ct);
        var pair = JsonNode.Parse(await refreshed.Content.ReadAsStringAsync(Ct))!;
        refreshed.StatusCode.ShouldBe(HttpStatusCode.OK, pair.ToJsonString());
        var (access, refresh) = (pair["accessToken"]!.GetValue<string>(), pair["refreshToken"]!.GetValue<string>());
        using var user = node.Http(access);
        (await user.GetAsync("api/v1/devices?limit=1", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await using var live = await LiveClient.StartAsync(node.BaseAddress, access, HttpTransportType.WebSockets, Ct);
        (await live.Connection.InvokeAsync<long>("Ping", 0L, Ct)).ShouldBeGreaterThan(0);

        // A token IDN did not sign is refused by both.
        var forged = access[..^6] + (access.EndsWith("AAAAAA", StringComparison.Ordinal) ? "BBBBBB" : "AAAAAA");
        using (var impostor = node.Http(forged))
        {
            (await impostor.GetAsync("api/v1/devices?limit=1", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        await Should.ThrowAsync<HttpRequestException>(() => LiveClient.StartAsync(node.BaseAddress, forged, HttpTransportType.WebSockets, Ct));

        var session = JsonNode.Parse(await user.GetStringAsync("api/v1/auth/me", Ct))!["session"]!["id"]!.GetValue<string>();
        using var admin = await node.AdminAsync(Ct);
        var watch = Stopwatch.StartNew();
        var revoke = await admin.DeleteAsync($"api/v1/sessions/{session}", Ct);
        revoke.IsSuccessStatusCode.ShouldBeTrue(await revoke.Content.ReadAsStringAsync(Ct));

        var rest = await ElapsedUntilAsync(watch, async () => (await user.GetAsync("api/v1/devices?limit=1", Ct)).StatusCode == HttpStatusCode.Unauthorized, "REST refusal");
        var hub = await ElapsedUntilAsync(watch, () => Task.FromResult(live.Closed.IsCompleted), "hub closure");

        rest.ShouldBeLessThanOrEqualTo(TimeSpan.FromSeconds(1), "REST refuses the revoked session within 1 s");
        hub.ShouldBeLessThanOrEqualTo(TimeSpan.FromSeconds(1), "the hub closes the revoked session within 1 s");
        live.Closings.Select(c => c.Reason).ShouldBe(["sessionRevoked"]);
        await Should.ThrowAsync<HttpRequestException>(() => LiveClient.StartAsync(node.BaseAddress, access, HttpTransportType.WebSockets, Ct));
        var refused = await anonymous.PostAsJsonAsync("api/v1/auth/refresh", new { refreshToken = refresh, clientKind = "mobile", clientInstanceId = instance }, Ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, await refused.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task X_API_IDN_C_002_Web_and_mobile_tokens_are_refused_by_every_configuration_endpoint()
    {
        await using var node = await StartAsync(nameof(X_API_IDN_C_002_Web_and_mobile_tokens_are_refused_by_every_configuration_endpoint));
        var endpoints = ConfigurationEndpoints(node);
        endpoints.Count.ShouldBeGreaterThan(10, "the M1 configuration endpoints are found");

        // A session may send 100 requests at once (spec API §4.2): one of its own for every 50 endpoints.
        foreach (var (part, kind) in endpoints.Chunk(50).SelectMany(part => new[] { (part, "web"), (part, "mobile") }))
        {
            var (token, _, body) = await node.SignInAsync(kind, Ct);
            body["session"]?["clientKind"]?.GetValue<string>().ShouldBe(kind);
            using var client = node.Http(token);
            foreach (var (method, path) in part)
            {
                using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
                request.Headers.TryAddWithoutValidation("If-Match", "\"1\"");
                var response = await client.SendAsync(request, Ct);
                var problem = await ProblemAsync(response, HttpStatusCode.Forbidden, "api.client_kind.not_allowed", $"{kind} {method} {path}");
                problem["args"]!["required"]!.GetValue<string>().ShouldBe("desktop", $"{kind} {method} {path}");
            }
        }
    }

    [Fact]
    public async Task X_API_IDN_C_003_The_cookies_of_the_web_client_say_to_no_endpoint_but_the_refresh_who_somebody_is()
    {
        await using var node = await StartAsync(nameof(X_API_IDN_C_003_The_cookies_of_the_web_client_say_to_no_endpoint_but_the_refresh_who_somebody_is),
            new Dictionary<string, string?> { ["Api:RateLimits:AnonymousPerSecond"] = "100000", ["Api:RateLimits:AnonymousBurst"] = "100000" });
        using var client = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = node.BaseAddress };
        var instance = "contract-" + Guid.NewGuid().ToString("N");
        using var signIn = await client.PostAsJsonAsync("api/v1/auth/sign-in",
            new { login = ContractNode.AdminLogin, password = ContractNode.AdminPassword, clientKind = "web", clientInstanceId = instance }, Ct);
        signIn.StatusCode.ShouldBe(HttpStatusCode.OK, await signIn.Content.ReadAsStringAsync(Ct));
        var cookies = signIn.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]).ToArray();
        cookies.Length.ShouldBe(2);
        var csrf = cookies.Single(c => c.StartsWith("__Host-wp_csrf=", StringComparison.Ordinal)).Split('=', 2)[1];

        var (asked, different) = (0, new List<string>());
        foreach (var (method, path) in Endpoints(node, e => e.RoutePattern.RawText!.TrimStart('/') is var r && r.StartsWith("api/", StringComparison.Ordinal) && !r.EndsWith("auth/refresh", StringComparison.Ordinal)))
        {
            var (with, without) = (await StatusAsync(method, path, true), await StatusAsync(method, path, false));
            asked += without == HttpStatusCode.Unauthorized ? 1 : 0;
            if (with != without)
            {
                different.Add($"{method} {path}: {with} with the cookies, {without} without");
            }
        }

        different.ShouldBeEmpty();
        asked.ShouldBeGreaterThan(200, "endpoints that ask who somebody is");

        // The session was there all the time: the refresh takes it.
        (await StatusAsync("POST", "api/v1/auth/refresh", true)).ShouldBe(HttpStatusCode.OK);

        async Task<HttpStatusCode> StatusAsync(string method, string path, bool withCookies)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (method is not "GET")
            {
                request.Content = path.EndsWith("auth/refresh", StringComparison.Ordinal) ? JsonContent.Create(new { clientKind = "web", clientInstanceId = instance }) : new StringContent("{}", Encoding.UTF8, "application/json");
            }

            if (withCookies)
            {
                request.Headers.Add("Cookie", string.Join("; ", cookies));
                request.Headers.Add("X-Watchpoint-Csrf", csrf);
            }

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
            return response.StatusCode;
        }
    }

    [Fact]
    public async Task X_API_IDN_C_004_The_settings_of_the_web_client_reach_the_node()
    {
        await using var node = await StartAsync(nameof(X_API_IDN_C_004_The_settings_of_the_web_client_reach_the_node),
            new Dictionary<string, string?> { ["Web:AllowedNetworks:0"] = "192.0.2.0/24" });
        using var client = node.Http();
        var refused = await client.PostAsJsonAsync("api/v1/auth/sign-in",
            new { login = ContractNode.AdminLogin, password = ContractNode.AdminPassword, clientKind = "web", clientInstanceId = "contract" }, Ct);
        await ProblemAsync(refused, HttpStatusCode.Forbidden, "identity.web.network_not_allowed", "sign-in");

        using var admin = await node.AdminAsync(Ct);
        (await admin.GetAsync("api/v1/devices?limit=1", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task X_API_REG_C_001_Every_registry_error_maps_to_its_documented_status_and_is_translated()
    {
        await using var node = await StartAsync(nameof(X_API_REG_C_001_Every_registry_error_maps_to_its_documented_status_and_is_translated));
        var documented = DocumentedRegistryErrors();
        var statuses = DocumentedStatuses();
        var catalogues = ErrorCatalogues();
        var built = BuiltRegistryErrors();

        // Every code REG can return is documented, with its kind; every documented code is one REG returns.
        built.Select(e => e.Code).Where(c => c.StartsWith("registry.", StringComparison.Ordinal)).Distinct().Order()
            .ShouldBe(documented.Keys.Order(), "RegistryErrors and REG §9 list the same codes");
        foreach (var (code, builtKind, status, args) in built)
        {
            var expected = documented.TryGetValue(code, out var kind) ? statuses[kind.Replace(OfField, string.Empty, StringComparison.Ordinal)] : SpecialStatus(code);
            status.ShouldBe(expected, code);
            if (documented.ContainsKey(code))
            {
                builtKind.ShouldBe(kind, code);
            }

            foreach (var (culture, catalogue) in catalogues)
            {
                var text = Lookup(catalogue, code);
                text.ShouldNotBeNullOrWhiteSpace($"{culture} translates errors.{code}");
                foreach (Match placeholder in PlaceholderPattern().Matches(text!))
                {
                    args.ContainsKey(placeholder.Groups[1].Value).ShouldBeTrue($"{culture} errors.{code} uses {{{placeholder.Groups[1].Value}}}, an argument the error carries");
                }
            }
        }

        // Through the real API: the problem details carry the code, the translation key and the mapped status.
        using var admin = await node.AdminAsync(Ct);
        var device = (await ImportedAsync(node))[0];
        var registry = node.Get<IRegistryReader>();
        var root = registry.Root();
        var parent = registry.GetLocationTree().First(l => l.ParentId is not null && registry.GetLocationTree().Any(c => c.ParentId == l.Id));
        var server = registry.GetServersOfConnection(node.Get<IConnectionManager>().List().Single().Id)[0];
        var calls = new (string Code, Func<Task<HttpResponseMessage>> Call)[]
        {
            ("registry.device.not_found", () => admin.GetAsync($"api/v1/devices/{Guid.NewGuid()}", Ct)),
            ("registry.location.not_found", () => admin.GetAsync($"api/v1/locations/{Guid.NewGuid()}", Ct)),
            ("registry.server.not_found", () => admin.GetAsync($"api/v1/servers/{Guid.NewGuid()}", Ct)),
            ("registry.location.root_immutable", () => BatchAsync(admin, new { op = "deleteLocation", id = root.Value })),
            ("registry.location.not_empty", () => BatchAsync(admin, new { op = "deleteLocation", id = parent.Id.Value })),
            ("registry.server.not_empty", () => BatchAsync(admin, new { op = "deleteServer", id = server.Id.Value, deleteDevices = false })),
            ("registry.tag.not_found", () => BatchAsync(admin, new { op = "deleteTag", id = Guid.NewGuid() })),
            ("common.version.conflict", () => BatchAsync(admin, new { op = "patchDevice", id = device.Id.Value, patch = new { enabled = true }, expectedVersion = device.Version + 100 })),
        };
        foreach (var (code, call) in calls)
        {
            var response = await call();
            var expected = documented.TryGetValue(code, out var kind) ? statuses[kind] : SpecialStatus(code);
            var problem = await ProblemAsync(response, (HttpStatusCode)expected, code, code);
            problem["messageKey"]!.GetValue<string>().ShouldBe("errors." + code);
            problem["title"]!.GetValue<string>().ShouldBe(code);
            Lookup(catalogues["en"], code).ShouldNotBeNullOrWhiteSpace();
        }
    }

    [Fact]
    public async Task X_API_STA_C_001_Devices_topic_snapshot_equals_the_REST_state_batch_at_the_same_sequence()
    {
        await using var node = await StartAsync(nameof(X_API_STA_C_001_Devices_topic_snapshot_equals_the_REST_state_batch_at_the_same_sequence));
        var ids = (await ImportedAsync(node)).Select(d => d.Id.Value).ToList();
        ids.Count.ShouldBeGreaterThan(20);
        var (token, _, _) = await node.SignInAsync("desktop", Ct);
        using var admin = node.Http(token);
        await using var live = await LiveClient.StartAsync(node.BaseAddress, token, HttpTransportType.WebSockets, Ct);
        // The live topics' one sequence domain is the STA change feed (STA §6.5, API §8.4).
        var feed = node.Get<IStateChangeFeed>();
        var filter = JsonSerializer.Serialize(new { ids });

        // The seeded simulator keeps changing doors: compare a snapshot and a batch read with no change in between.
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var before = feed.LastSequence;
            var subscription = "devices-" + attempt;
            var result = await live.SubscribeAsync("devices", filter, subscription, Ct);
            result.Error.ShouldBeNull();
            var snapshot = await Eventually.UntilAsync(() => live.SnapshotItems<DeviceStateItem>(subscription), TestTimeouts.Default, "the snapshot", ct: Ct);
            var batch = JsonNode.Parse(await (await admin.PostAsJsonAsync("api/v1/states/batch", new { ids }, Ct)).Content.ReadAsStringAsync(Ct))!["items"]!.AsArray();
            await live.Connection.InvokeAsync("Unsubscribe", result.SubscriptionId, Ct);
            if (feed.LastSequence != before)
            {
                continue;
            }

            result.Resumed.ShouldBeFalse();
            result.Sequence.ShouldBe(before, "the snapshot is at the current change-feed sequence");
            live.SnapshotSequence(subscription).ShouldBe(before);
            snapshot.Select(s => s.Id).Order().ShouldBe(ids.Order());
            var rest = batch.ToDictionary(i => Guid.Parse(i!["id"]!.GetValue<string>()), i => i!);
            rest.Keys.Order().ShouldBe(ids.Order());
            foreach (var item in snapshot)
            {
                Same(item, rest[item.Id]);
            }

            return;
        }

        throw new ShouldAssertException("The node never stayed quiet for the time of one snapshot and one batch read.");
    }

    [Fact]
    public async Task X_API_STA_C_002_Resume_uses_the_STA_change_ring_and_falls_back_to_a_snapshot_outside_it()
    {
        await using var node = await StartAsync(nameof(X_API_STA_C_002_Resume_uses_the_STA_change_ring_and_falls_back_to_a_snapshot_outside_it),
            new Dictionary<string, string?> { ["State:RecentChanges"] = "10000" });
        var connection = node.Get<IConnectionManager>().List().Single().Id;
        var doors = (await ImportedAsync(node)).Where(d => d.Type.Id.Value == "ac.door").Take(2).Select(d => d.Id).ToArray();
        var (a, b) = (doors[0], doors[1]);
        var filter = JsonSerializer.Serialize(new { ids = doors.Select(d => d.Value) });
        var (token, _, _) = await node.SignInAsync("desktop", Ct);

        // A snapshot, then a delta: a delta is always above the sequence the client already holds (API §8.4).
        long seen;
        string? epoch;
        await using (var first = await LiveClient.StartAsync(node.BaseAddress, token, HttpTransportType.WebSockets, Ct))
        {
            var result = await first.SubscribeAsync("devices", filter, "doors", Ct);
            result.Error.ShouldBeNull();
            await Eventually.UntilAsync(() => first.SnapshotItems<DeviceStateItem>("doors"), TestTimeouts.Default, "the snapshot", ct: Ct);
            var snapshotSequence = first.SnapshotSequence("doors")!.Value;
            await IngestAsync(node, [Toggle(node, a, connection)]);
            var delta = await Eventually.UntilAsync(() => first.Deltas<DeviceStateDeltaItem>("doors").Where(d => d.Item.Id == a.Value).ToList() is { Count: > 0 } found ? found : null,
                TestTimeouts.Container, "the delta of door A", ct: Ct);
            seen = first.Deltas<DeviceStateDeltaItem>("doors").Max(d => d.Sequence);
            epoch = first.FeedEpoch;
            delta[^1].Sequence.ShouldBeGreaterThan(snapshotSequence, "a delta after the snapshot is above the snapshot's sequence; a client drops it otherwise");
        }

        // Within the ring: resumed, only the missed changes, no snapshot.
        await IngestAsync(node, [Toggle(node, b, connection)]);
        await WaitAppliedAsync(node);
        await using (var second = await LiveClient.StartAsync(node.BaseAddress, token, HttpTransportType.WebSockets, Ct))
        {
            var result = await second.SubscribeAsync("devices", filter, "doors", Ct, resumeFrom: seen, feedEpoch: epoch);
            result.Error.ShouldBeNull();
            result.Resumed.ShouldBeTrue("the ring holds every change since the last delta seen");
            var missed = await Eventually.UntilAsync(() => second.Deltas<DeviceStateDeltaItem>("doors").Any(d => d.Item.Id == b.Value) ? second.Deltas<DeviceStateDeltaItem>("doors") : null,
                TestTimeouts.Container, "the missed change of door B", ct: Ct);
            missed.ShouldAllBe(d => d.Sequence > seen);
            second.SnapshotItems<DeviceStateItem>("doors").ShouldBeNull();
            result.Sequence.ShouldBe(missed.Max(d => d.Sequence));
            seen = result.Sequence;
        }

        // Outside the ring (more changes than State:RecentChanges since): a snapshot of the current states.
        var flood = new List<Observation>();
        var value = Value(node, a);
        for (var i = 0; i < 10_500; i++)
        {
            value = value == "open" ? "closed" : "open";
            flood.Add(Observe(a, connection, _position, WpValue.Enum(value)));
        }

        await IngestAsync(node, flood);
        await WaitAppliedAsync(node);
        node.Get<IStateChangeFeed>().GetChangesSince(seen, 1).ShouldBeNull("the ring no longer holds the sequence the client saw");
        await using (var third = await LiveClient.StartAsync(node.BaseAddress, token, HttpTransportType.WebSockets, Ct))
        {
            var result = await third.SubscribeAsync("devices", filter, "doors", Ct, resumeFrom: seen, feedEpoch: epoch);
            result.Error.ShouldBeNull();
            result.Resumed.ShouldBeFalse();
            var snapshot = await Eventually.UntilAsync(() => third.SnapshotItems<DeviceStateItem>("doors"), TestTimeouts.Default, "the snapshot", ct: Ct);
            snapshot.Select(s => s.Id).Order().ShouldBe(doors.Select(d => d.Value).Order());
            JsonNode.DeepEquals(JsonNode.Parse(snapshot.Single(s => s.Id == a.Value).Properties[_position.Value].ValueJson!), JsonSerializer.SerializeToNode(WpValue.Enum(Value(node, a))))
                .ShouldBeTrue("the snapshot holds door A's current position");
            third.SnapshotSequence("doors").ShouldBe(result.Sequence);
        }

        // After a restart the ring starts again: a new snapshot, and the deltas after it are still above its sequence.
        await node.RestartAsync(Ct);
        await using (var fourth = await LiveClient.StartAsync(node.BaseAddress, token, HttpTransportType.WebSockets, Ct))
        {
            var result = await fourth.SubscribeAsync("devices", filter, "doors", Ct, resumeFrom: seen, feedEpoch: epoch);
            result.Error.ShouldBeNull();
            result.Resumed.ShouldBeFalse("a restarted node cannot replay changes from before the restart");
            await Eventually.UntilAsync(() => fourth.SnapshotItems<DeviceStateItem>("doors"), TestTimeouts.Default, "the snapshot after the restart", ct: Ct);
            var snapshotSequence = fourth.SnapshotSequence("doors")!.Value;
            await IngestAsync(node, [Toggle(node, b, connection)]);
            var delta = await Eventually.UntilAsync(() => fourth.Deltas<DeviceStateDeltaItem>("doors").Where(d => d.Item.Id == b.Value).ToList() is { Count: > 0 } found ? found : null,
                TestTimeouts.Container, "the delta of door B after the restart", ct: Ct);
            delta[^1].Sequence.ShouldBeGreaterThan(snapshotSequence, "after a restart too, a delta is above the snapshot's sequence (API §8.4); a client drops it otherwise");
        }
    }

    [Fact]
    public async Task X_API_MOD_C_001_Types_bundle_and_symbols_are_served_for_every_standard_type_and_state()
    {
        await using var node = await StartAsync(nameof(X_API_MOD_C_001_Types_bundle_and_symbols_are_served_for_every_standard_type_and_state));
        using var admin = await node.AdminAsync(Ct);
        var library = Path.Combine(ContractNode.RepositoryRoot(), "types");
        var standard = Directory.GetFiles(Path.Combine(library, "device-types"), "*.json").Select(f => JsonNode.Parse(File.ReadAllText(f))!).ToList();
        var cultures = Directory.GetFiles(Path.Combine(library, "i18n"), "*.json").Select(Path.GetFileNameWithoutExtension).ToList();
        standard.Count.ShouldBeGreaterThan(0);
        cultures.ShouldContain("en");

        var served = JsonNode.Parse(await admin.GetStringAsync("api/v1/types", Ct))!["items"]!.AsArray();
        var bundles = new Dictionary<string, JsonNode>();
        foreach (var culture in cultures)
        {
            using var anonymous = node.Http();
            var response = await anonymous.GetAsync($"api/v1/i18n/types/{culture}", Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, culture);
            bundles[culture!] = JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;
        }

        foreach (var type in standard)
        {
            var id = type["id"]!.GetValue<string>();
            var version = type["version"]!.GetValue<string>();
            var summary = served.SingleOrDefault(t => t!["ref"]!["id"]!.GetValue<string>() == id && t["ref"]!["version"]!.GetValue<string>() == version);
            summary.ShouldNotBeNull($"GET /types lists {id} {version}");
            var typeResponse = await admin.GetAsync($"api/v1/types/{id}/versions/{version}", Ct);
            typeResponse.StatusCode.ShouldBe(HttpStatusCode.OK, $"{id}: {await typeResponse.Content.ReadAsStringAsync(Ct)}{Environment.NewLine}{node.Problems()}");

            var symbol = type["display"]!["symbol"]!.GetValue<string>();
            foreach (var state in Enum.GetValues<OverallState>())
            {
                var name = JsonNamingPolicy.CamelCase.ConvertName(state.ToString());
                var response = await admin.GetAsync($"api/v1/symbols/{symbol}/{name}.svg", Ct);
                response.StatusCode.ShouldBe(HttpStatusCode.OK, $"{symbol} {name}");
                response.Content.Headers.ContentType!.MediaType.ShouldBe("image/svg+xml");
                (await response.Content.ReadAsStringAsync(Ct)).ShouldContain("<svg", Case.Sensitive, $"{symbol} {name}");
            }

            foreach (var (culture, bundle) in bundles)
            {
                Text(bundle, ["types", .. id.Split('.'), "name"]).ShouldNotBeNullOrWhiteSpace($"{culture}: name of {id}");
                foreach (var capability in summary!["capabilities"]!.AsArray().Select(c => c!.GetValue<string>()))
                {
                    Text(bundle, ["capabilities", capability, "name"]).ShouldNotBeNullOrWhiteSpace($"{culture}: name of {capability} ({id})");
                    var definition = JsonNode.Parse(File.ReadAllText(Path.Combine(library, "capabilities", capability + ".json")))!;
                    foreach (var property in definition["properties"]?.AsArray() ?? [])
                    {
                        var path = new[] { "capabilities", capability, "properties", property!["id"]!.GetValue<string>() };
                        Text(bundle, [.. path, "name"]).ShouldNotBeNullOrWhiteSpace($"{culture}: {string.Join('.', path)}");
                        foreach (var value in property["enumValues"]?.AsArray() ?? [])
                        {
                            Text(bundle, [.. path, "values", value!["code"]!.GetValue<string>()]).ShouldNotBeNullOrWhiteSpace($"{culture}: {string.Join('.', path)} = {value["code"]}");
                        }
                    }
                }
            }
        }
    }

    [Fact]
    public async Task X_API_IRT_C_001_Connection_test_create_start_and_stop_through_the_API_show_on_the_connections_topic()
    {
        await using var node = await StartAsync(nameof(X_API_IRT_C_001_Connection_test_create_start_and_stop_through_the_API_show_on_the_connections_topic));
        var (token, _, _) = await node.SignInAsync("desktop", Ct);
        using var admin = node.Http(token);
        await using var live = await LiveClient.StartAsync(node.BaseAddress, token, HttpTransportType.WebSockets, Ct);
        (await live.SubscribeAsync("connections", "{}", "connections", Ct)).Error.ShouldBeNull();
        var before = await Eventually.UntilAsync(() => live.SnapshotItems<ConnectionStatusItem>("connections"), TestTimeouts.Default, "the connections snapshot", ct: Ct);
        var settings = new { profile = "office", doors = 2, zonesPerArea = 1, areas = 1, seed = 7 };

        var test = await admin.PostAsJsonAsync("api/v1/connections/test", new { packageId = "watchpoint.integration.simulator", serverType = "sim.server", settings }, Ct);
        var tested = JsonNode.Parse(await test.Content.ReadAsStringAsync(Ct))!;
        test.StatusCode.ShouldBe(HttpStatusCode.OK, tested.ToJsonString());
        tested["success"]!.GetValue<bool>().ShouldBeTrue(tested.ToJsonString());

        var created = await admin.PostAsJsonAsync("api/v1/connections", new
        {
            name = "Contract simulator",
            packageId = "watchpoint.integration.simulator",
            serverType = "sim.server",
            settings,
            locationId = node.Get<IRegistryReader>().Root().Value,
            autoImport = false,
            startNow = true,
        }, Ct);
        var body = JsonNode.Parse(await created.Content.ReadAsStringAsync(Ct))!;
        created.StatusCode.ShouldBe(HttpStatusCode.Created, body.ToJsonString());
        var id = Guid.Parse(body["id"]!.GetValue<string>());
        before.ShouldNotContain(c => c.Id == id);

        var manager = node.Get<IConnectionManager>();
        await SeenAsync(live, manager, id, s => s == "connected", "connected after creation");
        (await admin.PostAsync($"api/v1/connections/{id}/stop", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await SeenAsync(live, manager, id, s => s == "disabled", "disabled after stop");
        (await admin.PostAsync($"api/v1/connections/{id}/start", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await Eventually.UntilAsync(() => States(live, id).LastIndexOf("connected") > States(live, id).IndexOf("disabled"),
            TestTimeouts.Container, $"connected again after start: {string.Join(" → ", States(live, id))}", ct: Ct);

        // The topic's items follow IRT's transitions in order, and the last one is IRT's state.
        var states = States(live, id);
        states.IndexOf("connected").ShouldBeLessThan(states.IndexOf("disabled"), string.Join(" → ", states));
        states[^1].ShouldBe(Camel(manager.GetStatus(ConnectionId.From(id)).State));
    }

    internal static async Task<JsonNode> ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code, string? because = null)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(status, $"{because}: {text}");
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json", because);
        var problem = JsonNode.Parse(text)!;
        problem["code"]!.GetValue<string>().ShouldBe(code, because);
        problem["status"]!.GetValue<int>().ShouldBe((int)status, because);
        problem["traceId"]!.GetValue<string>().ShouldNotBeNullOrEmpty(because);
        return problem;
    }

    /// <summary>Every endpoint marked as a configuration endpoint, with a path that matches its route.</summary>
    internal static List<(string Method, string Path)> ConfigurationEndpoints(ContractNode node) =>
        Endpoints(node, e => e.Metadata.GetMetadata<ConfigurationEndpointMarker>() is not null);

    private static List<(string Method, string Path)> Endpoints(ContractNode node, Func<RouteEndpoint, bool> which)
    {
        var list = new List<(string, string)>();
        foreach (var endpoint in node.Get<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            if (!which(endpoint))
            {
                continue;
            }

            var path = string.Join('/', endpoint.RoutePattern.PathSegments.Select(s => string.Concat(s.Parts.Select(Part))));
            foreach (var method in endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["POST"])
            {
                list.Add((method, path));
            }
        }

        return list;

        static string Part(RoutePatternPart part) => part switch
        {
            RoutePatternLiteralPart literal => literal.Content,
            RoutePatternSeparatorPart separator => separator.Content,
            RoutePatternParameterPart parameter when parameter.ParameterPolicies.Any(p => p.Content is "guid") => Guid.NewGuid().ToString(),
            RoutePatternParameterPart parameter when parameter.ParameterPolicies.Any(p => p.Content is "long" or "int") => "1",
            _ => "contract",
        };
    }

    private static async Task<TimeSpan> ElapsedUntilAsync(Stopwatch watch, Func<Task<bool>> condition, string what)
    {
        while (!await condition())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(15))
            {
                throw new ShouldAssertException($"No {what} 15 s after the revocation.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, Ct);
        }

        return watch.Elapsed;
    }

    private static Task<HttpResponseMessage> BatchAsync(HttpClient client, object change) =>
        client.PostAsJsonAsync("api/v1/registry/batch", new { changes = new[] { change } }, Ct);

    /// <summary>REG §9: code → kind, warnings excluded; <c>a.b.c</c> / <c>d.e</c> rows share the first code's module prefix.</summary>
    private static Dictionary<string, string> DocumentedRegistryErrors()
    {
        var spec = File.ReadAllText(Path.Combine(ContractNode.RepositoryRoot(), "Architecture", "specs", "REG-registry.md"));
        var section = spec[spec.IndexOf("## 9. Errors", StringComparison.Ordinal)..];
        section = section[..section.IndexOf("\n## ", 5, StringComparison.Ordinal)];
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in section.Split('\n').Where(l => l.StartsWith("| `", StringComparison.Ordinal)))
        {
            var cells = row.Split('|');
            var kind = cells[2].Trim();
            if (kind.StartsWith('('))
            {
                continue;
            }

            foreach (var code in CodePattern().Matches(cells[1]).Select(m => m.Groups[1].Value))
            {
                errors[code.StartsWith("registry.", StringComparison.Ordinal) ? code : "registry." + code] = kind;
            }
        }

        return errors;
    }

    /// <summary>What REG §9 writes after the kind of an error that belongs to one field.</summary>
    private const string OfField = " (field)";

    /// <summary>README §6.2: ErrorKind → HTTP status.</summary>
    private static Dictionary<string, int> DocumentedStatuses()
    {
        var readme = File.ReadAllText(Path.Combine(ContractNode.RepositoryRoot(), "Architecture", "README.md"));
        return StatusRowPattern().Matches(readme).ToDictionary(m => m.Groups[1].Value, m => int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>The codes API §5.4 maps whatever their kind.</summary>
    private static int SpecialStatus(string code) => code switch
    {
        "common.version.conflict" => 412,
        "common.version.required" => 428,
        "api.request.too_large" => 413,
        _ => throw new ShouldAssertException($"{code} is neither in REG §9 nor one of API §5.4's fixed codes."),
    };

    /// <summary>Every error <see cref="RegistryErrors"/> builds, with its kind as REG §9 writes it. One of a field comes to the client in an error of the whole.</summary>
    private static List<(string Code, string Kind, int Status, IReadOnlyDictionary<string, object?> Args)> BuiltRegistryErrors() =>
        [.. typeof(RegistryErrors).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.ReturnType == typeof(Error) || m.ReturnType == typeof(FieldError))
            .Select(m => m.Invoke(null, [.. m.GetParameters().Select(Argument)]) switch
            {
                FieldError field when CommonErrors.ValidationFailed([field]) is var whole => (field.Code.Value, whole.Kind + OfField, HttpResults.StatusOf(whole), field.Args),
                Error error => (error.Code.Value, error.Kind.ToString(), HttpResults.StatusOf(error), error.Args),
                var other => throw new ShouldAssertException($"{m.Name} built {other}."),
            })];

    private static object? Argument(ParameterInfo parameter) => parameter.ParameterType switch
    {
        var t when t == typeof(string) => "x",
        var t when t == typeof(int) => 1,
        var t when t == typeof(long) => 1L,
        var t when t == typeof(long?) => 2L,
        var t => t.IsValueType ? Activator.CreateInstance(t) : null,
    };

    private static Dictionary<string, JsonNode> ErrorCatalogues()
    {
        var locales = Path.Combine(ContractNode.RepositoryRoot(), "src", "ui", "packages", "i18n", "locales");
        return Directory.GetDirectories(locales).ToDictionary(d => Path.GetFileName(d), d => JsonNode.Parse(File.ReadAllText(Path.Combine(d, "errors.json")))!, StringComparer.Ordinal);
    }

    private static string? Lookup(JsonNode catalogue, string code) => Text(catalogue, code.Split('.'));

    private static string? Text(JsonNode node, IEnumerable<string> path)
    {
        JsonNode? current = node;
        foreach (var segment in path)
        {
            current = current is JsonObject o && o.TryGetPropertyValue(segment, out var next) ? next : null;
        }

        return current is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
    }

    /// <summary>The seeded site's devices, once the simulator connection imported them all.</summary>
    private static async Task<List<Device>> ImportedAsync(ContractNode node)
    {
        var settings = JsonNode.Parse(File.ReadAllText(Path.Combine(ContractNode.RepositoryRoot(), "deploy", "dev", "seed", "sample-site.json")))!["connections"]![0]!["settings"]!;
        var doors = settings["doors"]!.GetValue<int>();
        return await Eventually.UntilAsync(() => Devices(node) is var found && found.Count(d => d.Type.Id.Value == "ac.door") >= doors ? found : null,
            TestTimeouts.Container, "the seeded devices are imported", ct: Ct);
    }

    private static List<Device> Devices(ContractNode node)
    {
        var devices = new List<Device>();
        string? cursor = null;
        do
        {
            var page = node.Get<IRegistryReader>().QueryDevices(new DeviceQuery(), new PageRequest(PageRequest.MaxLimit, cursor));
            devices.AddRange(page.Items);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return devices;
    }

    private static string Value(ContractNode node, DeviceId door) =>
        node.Get<IStateReader>().Get(door.Value).Value.Properties.TryGetValue(_position, out var property) && property.Value is { } value && value.TryAsEnum(out var code) ? code : "closed";

    private static Observation Toggle(ContractNode node, DeviceId door, ConnectionId connection) =>
        Observe(door, connection, _position, WpValue.Enum(Value(node, door) == "open" ? "closed" : "open"));

    private static async Task SeenAsync(LiveClient live, IConnectionManager manager, Guid id, Func<string, bool> state, string what) =>
        await Eventually.UntilAsync(() => live.Deltas<ConnectionStatusItem>("connections").Any(d => d.Item.Id == id && state(d.Item.State)),
            TestTimeouts.Container, $"{what} (IRT: {manager.GetStatus(ConnectionId.From(id)).State})", ct: Ct);

    /// <summary>A live snapshot item and the REST state of the same device carry the same state (STA §7.1 shape).</summary>
    private static void Same(DeviceStateItem live, JsonNode rest)
    {
        var because = live.Id.ToString();
        live.Kind.ShouldBe(rest["kind"]!.GetValue<string>(), because);
        live.TypeId.ShouldBe(rest["type"]!["id"]!.GetValue<string>(), because);
        live.TypeVersion.ShouldBe(rest["type"]!["version"]!.GetValue<string>(), because);
        live.Overall.ShouldBe(rest["overall"]!.GetValue<string>(), because);
        live.Underlying.ShouldBe(rest["underlying"]!.GetValue<string>(), because);
        live.Cause.ShouldBe(rest["cause"]?.GetValue<string>(), because);
        live.ServerUnavailable.ShouldBe(rest["serverUnavailable"]!.GetValue<bool>(), because);
        live.Sequence.ShouldBe(rest["sequence"]!.GetValue<long>(), because);
        live.UpdatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture).ShouldBe(rest["updatedAt"]!.GetValue<DateTimeOffset>().ToString("O", System.Globalization.CultureInfo.InvariantCulture), $"{because}: REST {rest["updatedAt"]}");
        live.Health.Connectivity.ShouldBe(rest["health"]!["connectivity"]!.GetValue<string>(), because);
        live.Health.Faults.ShouldBe(rest["health"]!["faults"]!.AsArray().Select(f => f!.GetValue<string>()), because);
        var properties = rest["properties"]!.AsObject();
        live.Properties.Keys.Order().ShouldBe(properties.Select(p => p.Key).Order(), because);
        foreach (var (path, property) in live.Properties)
        {
            var expected = properties[path]!;
            Normalise(property.ValueJson).ShouldBe(Normalise(expected["value"]?.ToJsonString()), $"{because} {path}");
            property.Quality.ShouldBe(expected["quality"]!.GetValue<string>(), $"{because} {path}");
            property.Sequence.ShouldBe(expected["sequence"]!.GetValue<long>(), $"{because} {path}");
            property.SourceTime.ShouldBe(expected["sourceTime"]?.GetValue<DateTimeOffset>(), $"{because} {path}");
        }

        static string? Normalise(string? json) => json is null or "null" ? null : JsonNode.Parse(json)!.ToJsonString();
    }

    private static List<string> States(LiveClient live, Guid id) =>
        [.. live.Deltas<ConnectionStatusItem>("connections").Where(d => d.Item.Id == id).Select(d => d.Item.State)];

    private static string Camel<T>(T value)
        where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    private Task<ContractNode> StartAsync(string name, IReadOnlyDictionary<string, string?>? settings = null) =>
        ContractNode.StartAsync(postgres, name, Ct, new ContractNodeOptions { Settings = settings ?? new Dictionary<string, string?>() });

    [GeneratedRegex(@"`([a-z_.]+)`")]
    private static partial Regex CodePattern();

    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex PlaceholderPattern();

    [GeneratedRegex(@"^\| `(\w+)`[^|]*\| (\d{3})", RegexOptions.Multiline)]
    private static partial Regex StatusRowPattern();
}
