using System.Net;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using Watchpoint.PushRelay.Requests;
using Watchpoint.PushRelay.Storage;
using Xunit;

namespace Watchpoint.PushRelay.Tests;

/// <summary>The relay faces the internet (spec PSH §5).</summary>
public sealed class ProtectionTests(RelayDatabase database)
{
    [Fact]
    public async Task PSH_U_027_The_login_of_the_relay_cannot_change_the_structure_of_the_database()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        foreach (var sql in new[] { "DROP TABLE relay.tokens", "DELETE FROM relay.migrations", "CREATE TABLE relay.more (id int)" })
        {
            (await Should.ThrowAsync<PostgresException>(() => relay.WithDbAsync(db => db.Database.ExecuteSqlRawAsync(sql, RelayHarness.Ct)))).SqlState.ShouldBe("42501", sql);
        }

        await Should.ThrowAsync<InvalidOperationException>(() => DatabaseSetup.RunAsync(RelayDatabase.Settings(relay.Connection, relay.Connection), RelayHarness.Ct));
    }

    [Fact]
    public async Task PSH_U_027_The_relay_does_not_start_with_settings_that_are_missing_or_wrong()
    {
        foreach (var (key, value) in new[]
        {
            ("PushRelay:PublicUrls:0", "http://push.example.com"),
            ("PushRelay:TokenKey", ""),
            ("PushRelay:TokenKey", "AAAA"),
            ($"PushRelay:RegistrationKeys:{RelayHarness.PortalKeyId}", "no key"),
            ("PushRelay:Apns:Key", "no key"),
            ("PushRelay:Fcm:ServiceAccount", "{}"),
        })
        {
            (await Should.ThrowAsync<InvalidOperationException>(async () => await (await RelayHarness.StartAsync(database, new() { [key] = value })).DisposeAsync()))
                .Message.ShouldContain(key.Replace(":0", "", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task PSH_U_028_A_site_is_counted_by_its_signature_also_when_all_sites_come_from_one_address()
    {
        await using var relay = await RelayHarness.StartAsync(database, new() { ["PushRelay:RequestsPerMinute"] = "2" });
        var (site, other) = (await relay.RegisteredAsync(), await relay.RegisteredAsync());
        foreach (var status in new[] { HttpStatusCode.NoContent, HttpStatusCode.NoContent, HttpStatusCode.TooManyRequests })
        {
            (await site.RemoveAsync("a")).StatusCode.ShouldBe(status);
            relay.Time.Advance(TimeSpan.FromMilliseconds(1));
        }

        (await other.RemoveAsync("a")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task PSH_U_028_Registrations_and_wrong_requests_are_counted_by_address()
    {
        await using var relay = await RelayHarness.StartAsync(database, new() { ["PushRelay:RequestsPerMinute"] = "2", ["PushRelay:RegistrationsPerMinute"] = "1" });
        var site = await relay.RegisteredAsync();
        (await TestSite.RefusalAsync(site.RegisterAsync(relay.Code(site)))).ShouldBe((429, "relay.too_many_requests"));

        var stranger = new TestSite(relay) { Id = site.Id };
        foreach (var status in new[] { 401, 401, 429 })
        {
            (await TestSite.RefusalAsync(stranger.RemoveAsync("a"))).Status.ShouldBe(status);
        }

        (await site.RemoveAsync("a")).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests, "the address is closed");
        site.Headers[PeerFilter.Header] = "203.0.113.2";
        (await site.RemoveAsync("a")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task PSH_U_031_Behind_a_proxy_that_nobody_named_wrong_requests_of_others_close_no_site_out()
    {
        await using var relay = await RelayHarness.StartAsync(database, new() { ["PushRelay:RequestsPerMinute"] = "2" });
        await using var another = await relay.SecondAsync(); // Each instance has a log of its own.
        var site = await relay.RegisteredAsync();
        relay.Log.Count(6111).ShouldBe(0);
        var stranger = new TestSite(relay) { Id = site.Id, Headers = { ["X-Forwarded-For"] = "198.51.100.7" } };
        for (var i = 0; i < 4; i++)
        {
            (await TestSite.RefusalAsync(stranger.RemoveAsync("a"))).Status.ShouldBe(401);
        }

        site.Headers["X-Forwarded-For"] = "198.51.100.8";
        (await site.RemoveAsync("a")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        relay.Log.Count(6111).ShouldBe(1, "said once");
    }

    [Fact]
    public async Task PSH_U_031_Of_known_proxies_the_address_before_them_counts()
    {
        await using var relay = await RelayHarness.StartAsync(database, new()
        {
            ["PushRelay:RequestsPerMinute"] = "1",
            ["PushRelay:KnownProxies:0"] = "10.1.0.0/16",
            ["PushRelay:KnownProxies:1"] = "10.9.0.1",
        });
        var site = await relay.RegisteredAsync();
        async Task<int> WrongAsync(string peer, string forwarded) =>
            (await TestSite.RefusalAsync(new TestSite(relay) { Id = site.Id, Headers = { [PeerFilter.Header] = peer, ["X-Forwarded-For"] = forwarded } }.RemoveAsync("a"))).Status;

        (await WrongAsync("10.1.2.3", "198.51.100.7")).ShouldBe(401);
        (await WrongAsync("10.1.4.5", "198.51.100.7")).ShouldBe(429, "the same sender through another balancer");
        (await WrongAsync("10.9.0.1", "198.51.100.8, 10.1.2.3")).ShouldBe(401, "two proxies in a row");
        (await WrongAsync("10.1.2.3", "192.0.2.1, 198.51.100.8")).ShouldBe(429, "what the sender wrote itself does not count");
        relay.Log.Count(6111).ShouldBe(0);
    }

    [Fact]
    public async Task PSH_U_028_A_body_that_is_too_long_is_refused_as_such()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        var site = await relay.RegisteredAsync();
        (await TestSite.RefusalAsync(site.SendAsync(HttpMethod.Post, "/v1/tokens/remove", new byte[ReceivedRequest.LongestBody + 1]))).ShouldBe((413, "relay.too_long"));

        var unknownLength = site.Request(HttpMethod.Post, "/v1/tokens/remove", new byte[ReceivedRequest.LongestBody + 1]);
        unknownLength.Headers.TransferEncodingChunked = true;
        (await TestSite.RefusalAsync(site.SendAsync(unknownLength))).ShouldBe((413, "relay.too_long"));
        (await TestSite.RefusalAsync(site.SendAsync(HttpMethod.Post, "/v1/tokens/remove", new byte[ReceivedRequest.LongestBody]))).ShouldBe((400, "relay.invalid"));
    }

    [Fact]
    public async Task PSH_U_028_Health_says_whether_the_database_answers()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        using var client = relay.Client();
        (await client.GetAsync("/v1/health", RelayHarness.Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await database.DropAsync(relay.Connection, RelayHarness.Ct);
        (await client.GetAsync("/v1/health", RelayHarness.Ct)).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public void PSH_U_029_Nothing_that_is_shipped_to_a_site_uses_the_relay()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "Directory.Packages.props")))
        {
            root = root.Parent;
        }

        Func<string, bool> ours = file => Path.GetRelativePath(root.FullName, file).Replace('\\', '/').Split('/') is [_, "pushrelay", ..];
        var projects = Directory.EnumerateFiles(Path.Combine(root.FullName, "src"), "*.*proj", SearchOption.AllDirectories).ToList();
        projects.Count(ours).ShouldBe(1);
        var shipped = projects.Where(file => !ours(file)).Append(Path.Combine(root.FullName, "src", "service", "Watchpoint.slnx")).ToList();
        shipped.Count.ShouldBeGreaterThan(20);
        shipped.ShouldAllBe(file => !File.ReadAllText(file).Contains("Watchpoint.PushRelay"));
    }
}
