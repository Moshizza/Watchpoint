using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;
using HostState = Watchpoint.Integrations.Hosting.Contracts.HostState;

namespace Watchpoint.IntegrationTests.Integrations;

/// <summary>
/// Remote integration hosts end to end (spec IHO §8–§10, IHO-I-009…014): a node on PostgreSQL and NATS serving its API over
/// HTTPS with the site certificate, and the real host program in remote mode, paired with a code and run in its own process
/// with its own data folder (a second machine as far as the link is concerned: mTLS, package push, buffering). Network cuts
/// go through a Toxiproxy container between the host and the node's host link listener.
/// </summary>
[Trait("layer", "I")]
[Trait("spec", "IHO")]
public sealed class RemoteHostIntegrationTests(PostgresContainerFixture postgres)
{
    private const int StateChanged = 1820; // IntegrationLog.ConnectionStateChanged
    private const int FailedOver = 1898; // IntegrationLog.ConnectionFailedOver
    private const int SessionOpened = 1961; // HostingLog.RemoteSession
    private const int LinkLost = 1962; // HostingLog.RemoteLinkLost

    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(90);
    private static readonly UserId _admin = UserId.From(Guid.CreateVersion7());

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>How long IHO-I-011 cuts the network: the spec's 10 minutes on a developer machine or with
    /// <c>WATCHPOINT_STRICT_TIMING=1</c> (as IHO-I-006), else 70 s, still past the host's longest reconnect delay (60 s).</summary>
    private static TimeSpan CutDuration => Environment.GetEnvironmentVariable("WATCHPOINT_STRICT_TIMING") == "1" ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(70);

    [Fact]
    public async Task IHO_I_009_A_host_paired_with_a_code_establishes_its_session_over_mTLS()
    {
        var port = ToxiproxyFixture.FreePort();
        await using var node = await StartAsync("iho-i009", $"https://127.0.0.1:{port}", $"https://localhost:{port}");
        var (hostId, data) = await RemoteHostProcess.PairAsync(node, "host-a", Ct);
        await using var host = RemoteHostProcess.Run(data);
        await Diagnosed(node, [host], async () =>
        {
            // Paired: the certificate, the key (owner-only outside Windows) and the node's addresses are stored by the host.
            File.Exists(Path.Combine(data, "host.json")).ShouldBeTrue();
            File.Exists(Path.Combine(data, "host.key")).ShouldBeTrue();
            if (!OperatingSystem.IsWindows())
            {
                File.GetUnixFileMode(Path.Combine(data, "host.key")).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            var config = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(data, "host.json"), Ct))!;
            config.ToJsonString().ShouldContain($"https://localhost:{port}");

            // The session: the host's client certificate was accepted by the node's mTLS listener, the host reports in.
            var ready = await HostAsync(node, hostId, h => h.State == HostState.Ready && h.Machine is not null, "the remote host is ready");
            ready.Kind.ShouldBe(HostKind.Remote);
            ready.Machine.ShouldBe(Environment.MachineName);
            ready.LastSeen.ShouldNotBeNull();
            ready.CertificateNotAfter.ShouldNotBeNull().ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddDays(300));

            // A code is single use: pairing another folder with it is refused, and a paired folder is never paired again.
            var (code, _) = await RemoteHostProcess.CreateCodeAsync(node, "host-b", Ct);
            var fingerprint = node.Services.GetRequiredService<Watchpoint.Secrets.Contracts.ISiteCertificateService>().GetCaFingerprintSha256();
            (await RemoteHostProcess.RunToEndAsync(["pair", code, node.HttpsAddress.ToString(), "--ca-fingerprint", fingerprint, "--data", data], Ct))
                .ExitCode.ShouldNotBe(0, "a paired folder refuses a second pairing");
            var other = Path.Combine(node.Data, "remote-hosts", "host-b");
            (await RemoteHostProcess.RunToEndAsync(["pair", code, node.HttpsAddress.ToString(), "--ca-fingerprint", new string('0', 64), "--data", other], Ct))
                .ExitCode.ShouldNotBe(0, "a CA fingerprint that does not match refuses the node");
            File.Exists(Path.Combine(other, "host.json")).ShouldBeFalse();
        });
    }

    [Fact]
    public async Task IHO_I_010_A_remote_host_receives_the_package_and_runs_the_simulator()
    {
        var port = ToxiproxyFixture.FreePort();
        await using var node = await StartAsync("iho-i010", $"https://127.0.0.1:{port}", $"https://localhost:{port}");
        var (hostId, data) = await RemoteHostProcess.PairAsync(node, "host-a", Ct);
        await using var host = RemoteHostProcess.Run(data);
        await Diagnosed(node, [host], async () =>
        {
            await HostAsync(node, hostId, h => h.State == HostState.Ready, "the remote host is ready");
            var connection = await CreateAsync(node, SimulatorPackage.Id, "sim.server",
                new { profile = "office", doors = 2, areas = 1, zonesPerArea = 1, seed = 3, activity = "busy" }, hostId);

            // The host had no package: it fetched it from the node (by manifest hash), checked its signature and runs it.
            Directory.EnumerateFiles(Path.Combine(data, "packages", SimulatorPackage.Id), "manifest.json", SearchOption.AllDirectories).ShouldNotBeEmpty();
            node.Connections.Get(connection).Value.HostMode.ShouldBe(HostMode.Remote);
            (await HostAsync(node, hostId, h => h.Connections.Contains(connection), "the connection runs on the remote host")).State.ShouldBe(HostState.Ready);
            var doors = await Eventually.UntilAsync(() => Devices(node, "ac.door") is { Count: >= 2 } found ? found : null, _wait, "doors imported", ct: Ct);
            await PollAsync(async () => (await node.ReadLogAsync(Ct)).Any(r => r.Envelope.Kind == RecordKinds.Property && r.Envelope.Dev is { } d && doors.Contains(d)),
                "the simulator's property reports reach the log through the host link");
        });
    }

    [Fact]
    public async Task IHO_I_011_A_network_cut_is_buffered_by_the_host_and_replayed_on_reconnect_without_loss()
    {
        var port = ToxiproxyFixture.FreePort();
        await using var proxy = await ToxiproxyFixture.StartAsync(null, Ct);
        var link = await proxy.CreateProxyAsync("link", port, Ct);
        await using var node = await StartAsync("iho-i011", $"https://127.0.0.1:{port}", $"https://127.0.0.1:{link.Port}");
        var (hostId, data) = await RemoteHostProcess.PairAsync(node, "host-a", Ct);
        await using var host = RemoteHostProcess.Run(data);
        await Diagnosed(node, [host], async () =>
        {
            var folder = TickerFolder(node, "i011");
            var connection = await TickerAsync(node, hostId, folder);
            var door = await DoorAsync(node);
            TickerPackage.Go(folder, 1, 100);
            await PollAsync(async () => (await Numbers(node, door)).Count == 100, "the first 100 events arrive live");

            await link.CutAsync(Ct);
            var started = TimeProvider.System.GetTimestamp();
            await HostAsync(node, hostId, h => h.State != HostState.Ready, "the node sees the link lost");

            // The host keeps running its connector: what it reports is durable in its buffer, so its flushes complete.
            TickerPackage.Go(folder, 2, 2_000);
            await Eventually.UntilAsync(() => TickerPackage.Done(folder, 2) is not null, _wait, "the connector flushed into the buffer while cut", ct: Ct);
            (await Numbers(node, door)).Count.ShouldBe(100, "nothing crossed the cut link");
            var left = CutDuration - TimeProvider.System.GetElapsedTime(started);
            if (left > TimeSpan.Zero)
            {
                await Task.Delay(left, TimeProvider.System, Ct);
            }

            await link.RestoreAsync(Ct);
            await HostAsync(node, hostId, h => h.State == HostState.Ready, "the host reconnects");
            await PollAsync(async () => (await Numbers(node, door)).Count >= 2_100, "the buffered events are replayed");

            // Event count equal: every number once, in order of source time; the replayed ones are flagged (their source time is
            // far older than Hosts:ReplayAlarmCutoff), the live ones are not.
            var events = await EventsAsync(node, door);
            events.Select(e => e.Number).ShouldBe(Enumerable.Range(1, 2_100).Select(i => (long)i), "no event lost or duplicated");
            events.Where(e => e.Number <= 100).ShouldAllBe(e => !e.Replayed);
            events.Where(e => e.Number > 100).ShouldAllBe(e => e.Replayed);
            node.Connections.GetStatus(connection).State.ShouldBe(ConnectionState.Connected);
            (await HostAsync(node, hostId, _ => true, "listed")).BufferDropped.ShouldBe(0);
        });
    }

    [Fact]
    public async Task IHO_I_012_A_full_buffer_drops_the_oldest_events_and_reports_the_count()
    {
        var port = ToxiproxyFixture.FreePort();
        await using var proxy = await ToxiproxyFixture.StartAsync(null, Ct);
        var link = await proxy.CreateProxyAsync("link", port, Ct);
        await using var node = await StartAsync("iho-i012", $"https://127.0.0.1:{port}", $"https://127.0.0.1:{link.Port}",
            new() { ["Hosts:BufferMaxMb"] = "1" });
        var (hostId, data) = await RemoteHostProcess.PairAsync(node, "host-a", Ct);
        await using var host = RemoteHostProcess.Run(data);
        await Diagnosed(node, [host], async () =>
        {
            const int Live = 100;
            const int Cut = 40_000;
            const int MaxBatchItems = 500; // Hosts:MaxBatchItems sent in Welcome
            var folder = TickerFolder(node, "i012");
            await TickerAsync(node, hostId, folder);
            var door = await DoorAsync(node);
            TickerPackage.Go(folder, 1, Live);
            await PollAsync(async () => (await Numbers(node, door)).Count == Live, "the live events arrive");

            await link.CutAsync(Ct);
            await HostAsync(node, hostId, h => h.State != HostState.Ready, "the node sees the link lost");
            TickerPackage.Go(folder, 2, Cut); // well beyond the 1 MiB limit the node sent in Welcome
            await Eventually.UntilAsync(() => TickerPackage.Done(folder, 2) is not null, _wait, "the connector flushed into the buffer while cut", ct: Ct);
            await link.RestoreAsync(Ct);

            // The drops are reported in the host's status and shown with the host (and logged as a warning).
            var dropped = (await HostAsync(node, hostId, h => h.State == HostState.Ready && h.BufferDropped > 0, "the drops are reported")).BufferDropped;
            dropped.ShouldBeLessThan(Cut);
            await PollAsync(async () => (await Numbers(node, door)).Count >= Live + Cut - dropped, "what was kept is replayed");
            node.Logs.Entries.ShouldContain(e => e.EventId == 1963, "HostingLog.RemoteBufferDropped");

            // The oldest buffered events went first: what arrived is the live ones and the newest of the cut, once each, in order.
            // The batch already read for sending when the link went down may still be delivered although the limit dropped
            // it from the buffer (counted as dropped): at most one batch of the oldest cut events besides the newest.
            var numbers = await Numbers(node, door);
            numbers.Distinct().Count().ShouldBe(numbers.Count, "no event twice");
            numbers.Where(n => n <= Live).ShouldBe(Enumerable.Range(1, Live).Select(i => (long)i), "the live events");
            var newest = Live + 1 + (int)dropped;
            numbers.Where(n => n >= newest).ShouldBe(Enumerable.Range(newest, Live + Cut - newest + 1).Select(i => (long)i),
                "the newest buffered events were kept");
            numbers.Count(n => n > Live && n < newest).ShouldBeLessThanOrEqualTo(MaxBatchItems, "only the batch in flight at the cut survives among the oldest");
        });
    }

    [Fact]
    public async Task IHO_I_013_Connections_of_a_host_that_stays_down_start_on_its_backup_host()
    {
        var port = ToxiproxyFixture.FreePort();
        await using var node = await StartAsync("iho-i013", $"https://127.0.0.1:{port}", $"https://localhost:{port}",
            new() { ["Hosts:FailoverDelay"] = "PT3S" });
        var (primaryId, primaryData) = await RemoteHostProcess.PairAsync(node, "host-a", Ct);
        var (backupId, backupData) = await RemoteHostProcess.PairAsync(node, "host-b", Ct);
        await using var primary = RemoteHostProcess.Run(primaryData);
        await using var backup = RemoteHostProcess.Run(backupData);
        await Diagnosed(node, [primary, backup], async () =>
        {
            // Both are up: a primary that takes longer than the (short) delay to connect would rightly be failed over from.
            await HostAsync(node, primaryId, h => h.State == HostState.Ready, "the primary host is ready");
            await HostAsync(node, backupId, h => h.State == HostState.Ready, "the backup host is ready");
            await SetBackupAsync(node, primaryId, backupId);
            var folder = TickerFolder(node, "i013");
            var connection = await TickerAsync(node, primaryId, folder);
            await HostAsync(node, primaryId, h => h.Connections.Contains(connection), "the connection runs on its own host first");
            Host(node, backupId)!.Connections.ShouldNotContain(connection, "nothing failed yet");
            var door = await DoorAsync(node);
            TickerPackage.Go(folder, 1, 10);
            await PollAsync(async () => (await Numbers(node, door)).Count == 10, "events through the primary host");

            // The node has the events before the primary's flush returns; kill it only once its connector is done with
            // go-1, else the backup's new connector consumes the leftover go-1 and then waits for go-2 forever.
            await Eventually.UntilAsync(() => TickerPackage.Finished(folder, 1), _wait, "the primary's connector finished batch 1", ct: Ct);
            await primary.KillAsync();

            // After Hosts:FailoverDelay the connection starts on the backup: a new connector there (numbering from 1 again).
            await HostAsync(node, backupId, h => h.Connections.Contains(connection), "the connection moved to the backup host");
            await Eventually.UntilAsync(() => node.Connections.GetStatus(connection).State == ConnectionState.Connected, _wait, "connected on the backup", ct: Ct);
            File.Delete(Path.Combine(folder, "done-1"));
            TickerPackage.Go(folder, 1, 10);
            await Eventually.UntilAsync(() => TickerPackage.Done(folder, 1) is not null, _wait, "the connector on the backup host runs", ct: Ct);
            await PollAsync(async () => (await Numbers(node, door)).Count == 20, "events through the backup host");
            Directory.EnumerateFiles(Path.Combine(backupData, "packages", TickerPackage.Id), "manifest.json", SearchOption.AllDirectories).ShouldNotBeEmpty();
        });
    }

    [Fact]
    public async Task IHO_I_013_A_host_that_connects_after_its_backup_keeps_its_connections()
    {
        // As after a restart of the node: the backup is back first, the primary a moment later, well within the delay (2 min).
        var port = ToxiproxyFixture.FreePort();
        await using var node = await StartAsync("iho-i013b", $"https://127.0.0.1:{port}", $"https://localhost:{port}");
        var (primaryId, primaryData) = await RemoteHostProcess.PairAsync(node, "host-a", Ct);
        var (backupId, backupData) = await RemoteHostProcess.PairAsync(node, "host-b", Ct);
        await using var backup = RemoteHostProcess.Run(backupData);
        await Diagnosed(node, [backup], async () =>
        {
            await HostAsync(node, backupId, h => h.State == HostState.Ready, "the backup host is ready");
            await SetBackupAsync(node, primaryId, backupId);
            var connection = await CreateTickerAsync(node, primaryId, TickerFolder(node, "i013b"));
            await StateAsync(node, connection, ConnectionState.Faulted, "the connection waits for its own host");

            await using var primary = RemoteHostProcess.Run(primaryData);
            await StateAsync(node, connection, ConnectionState.Connected, "connected once its own host is there");
            Host(node, primaryId)!.Connections.ShouldContain(connection);
            Host(node, backupId)!.Connections.ShouldNotContain(connection);
            node.Logs.WithEventId(FailedOver).ShouldBeEmpty("its host was never unavailable for the delay");
        });
    }

    [Fact]
    public async Task IHO_I_013_Connections_of_a_host_that_never_connects_start_on_its_backup_host()
    {
        // As after a restart of the node while the primary is dead: no link is lost, the delay still counts.
        var port = ToxiproxyFixture.FreePort();
        await using var node = await StartAsync("iho-i013c", $"https://127.0.0.1:{port}", $"https://localhost:{port}",
            new() { ["Hosts:FailoverDelay"] = "PT3S" });
        var (primaryId, _) = await RemoteHostProcess.PairAsync(node, "host-a", Ct);
        var (backupId, backupData) = await RemoteHostProcess.PairAsync(node, "host-b", Ct);
        await using var backup = RemoteHostProcess.Run(backupData);
        await Diagnosed(node, [backup], async () =>
        {
            await HostAsync(node, backupId, h => h.State == HostState.Ready, "the backup host is ready");
            await SetBackupAsync(node, primaryId, backupId);
            var connection = await CreateTickerAsync(node, primaryId, TickerFolder(node, "i013c"));
            await StateAsync(node, connection, ConnectionState.Faulted, "the connection waits for its own host first");
            await StateAsync(node, connection, ConnectionState.Connected, "connected on the backup after the delay");
            Host(node, backupId)!.Connections.ShouldContain(connection);
        });
    }

    [Fact]
    public async Task IHO_I_013_A_backup_host_given_to_a_running_connection_takes_it_over()
    {
        var port = ToxiproxyFixture.FreePort();
        await using var node = await StartAsync("iho-i013d", $"https://127.0.0.1:{port}", $"https://localhost:{port}",
            new() { ["Hosts:FailoverDelay"] = "PT3S" });
        var (primaryId, primaryData) = await RemoteHostProcess.PairAsync(node, "host-a", Ct);
        var (backupId, backupData) = await RemoteHostProcess.PairAsync(node, "host-b", Ct);
        await using var primary = RemoteHostProcess.Run(primaryData);
        await using var backup = RemoteHostProcess.Run(backupData);
        await Diagnosed(node, [primary, backup], async () =>
        {
            await HostAsync(node, primaryId, h => h.State == HostState.Ready, "the primary host is ready");
            await HostAsync(node, backupId, h => h.State == HostState.Ready, "the backup host is ready");
            var connection = await TickerAsync(node, primaryId, TickerFolder(node, "i013d"));
            await SetBackupAsync(node, primaryId, backupId);
            await primary.KillAsync();
            await HostAsync(node, backupId, h => h.Connections.Contains(connection), "the connection moved to the backup host");
            await StateAsync(node, connection, ConnectionState.Connected, "connected on the backup");
        });
    }

    [Fact]
    public async Task IHO_I_014_A_deleted_host_is_revoked_and_cannot_reconnect()
    {
        var port = ToxiproxyFixture.FreePort();
        await using var node = await StartAsync("iho-i014", $"https://127.0.0.1:{port}", $"https://localhost:{port}");
        var (hostId, data) = await RemoteHostProcess.PairAsync(node, "host-a", Ct);
        await using var host = RemoteHostProcess.Run(data);
        await Diagnosed(node, [host], async () =>
        {
            await HostAsync(node, hostId, h => h.State == HostState.Ready, "the remote host is ready");

            using var http = node.Http();
            using var deleted = await http.DeleteAsync($"api/v1/hosts/{hostId:D}", Ct);
            deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent, await deleted.Content.ReadAsStringAsync(Ct));
            await host.KillAsync();

            // Its certificate is still valid by date, but revoked: the handshake refuses it, again and again.
            await using var again = RemoteHostProcess.Run(data);
            await PollAsync(() => Task.FromResult(node.Logs.Entries.Count(e => e.EventId == 1971 && e.RenderedMessage.Contains("revoked", StringComparison.Ordinal)) >= 2),
                "the revoked host's handshakes are refused");
            node.Services.GetRequiredService<IHostRegistry>().All.ShouldNotContain(h => h.Id.Value == hostId);
            again.HasExited.ShouldBeFalse("the host keeps retrying (an operator re-pairs it), it does not crash");
        });
    }

    private Task<ConnectionNode> StartAsync(string name, string listen, string publicAddress, Dictionary<string, string?>? settings = null)
    {
        var all = new Dictionary<string, string?>(settings ?? [])
        {
            ["Hosts:Remote:Urls:0"] = listen,
            ["Hosts:Remote:PublicAddresses:0"] = publicAddress,
        };
        return ConnectionNode.StartAsync(postgres, name, new NodeOptions([], all, null) { Https = true, Packages = [TickerPackage.Package()] }, Ct);
    }

    private static string TickerFolder(ConnectionNode node, string name) => Directory.CreateDirectory(Path.Combine(node.Data, "ticker-" + name)).FullName;

    private static Task<ConnectionId> TickerAsync(ConnectionNode node, Guid hostId, string folder) =>
        CreateAsync(node, TickerPackage.Id, TickerPackage.ServerType, new { folder }, hostId, new JsonObject { ["password"] = "Ticker-Pa55word-2026" });

    /// <summary>As <see cref="TickerAsync"/>, without waiting for the connection to be connected.</summary>
    private static Task<ConnectionId> CreateTickerAsync(ConnectionNode node, Guid hostId, string folder) =>
        PostAsync(node, TickerPackage.Id, TickerPackage.ServerType, new { folder }, hostId, new JsonObject { ["password"] = "Ticker-Pa55word-2026" });

    private static async Task<ConnectionId> CreateAsync(ConnectionNode node, string packageId, string serverType, object settings, Guid hostId,
        JsonObject? secrets = null)
    {
        var id = await PostAsync(node, packageId, serverType, settings, hostId, secrets);
        await StateAsync(node, id, ConnectionState.Connected, "connected through the remote host");
        return id;
    }

    private static Task StateAsync(ConnectionNode node, ConnectionId id, ConnectionState state, string because) =>
        Eventually.UntilAsync(() => node.Connections.GetStatus(id).State == state, _wait, because, ct: Ct);

    private static async Task SetBackupAsync(ConnectionNode node, Guid host, Guid backup) =>
        (await node.Services.GetRequiredService<IHostRegistry>().UpdateAsync(HostId.From(host),
            new HostUpdate(null, null) { ChangesBackupHost = true, BackupHost = HostId.From(backup) }, null, _admin, Ct)).IsSuccess.ShouldBeTrue();

    private static async Task<ConnectionId> PostAsync(ConnectionNode node, string packageId, string serverType, object settings, Guid hostId, JsonObject? secrets)
    {
        using var http = node.Http();
        using var created = await http.PostAsJsonAsync("api/v1/connections", new JsonObject
        {
            ["name"] = packageId,
            ["packageId"] = packageId,
            ["serverType"] = serverType,
            ["settings"] = JsonSerializer.SerializeToNode(settings),
            ["locationId"] = node.Root.Value,
            ["autoImport"] = true,
            ["startNow"] = true,
            ["hostMode"] = "remote",
            ["hostId"] = hostId.ToString("D"),
            ["secrets"] = secrets,
        }, Ct);
        var text = await created.Content.ReadAsStringAsync(Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, text);
        return ConnectionId.From(Guid.Parse(JsonNode.Parse(text)!["id"]!.GetValue<string>()));
    }

    private static async Task<DeviceId> DoorAsync(ConnectionNode node) =>
        (await Eventually.UntilAsync(() => Devices(node, "ac.door") is [_] door ? door : null, _wait, "the ticker's door is imported", ct: Ct))[0];

    private static List<DeviceId> Devices(ConnectionNode node, string type) =>
        [.. node.Registry.QueryDevices(new DeviceQuery(), new PageRequest(PageRequest.MaxLimit)).Items.Where(d => d.Type.Id.Value == type).Select(d => d.Id)];

    /// <summary>The ticker's events in the log: their numbers (from the source time) and replay flags, by number.</summary>
    private static async Task<List<(long Number, bool Replayed)>> EventsAsync(ConnectionNode node, DeviceId door) =>
        [.. (await node.ReadLogAsync(Ct))
            .Where(r => r.Envelope.Kind == RecordKinds.Event && r.Envelope.Dev == door)
            .Select(r => ((long)(r.Envelope.Src!.Value - DateTimeOffset.UnixEpoch).TotalSeconds,
                r.Envelope.Body.TryGetProperty("replayed", out var flag) && flag.GetBoolean()))
            .OrderBy(e => e.Item1)];

    private static async Task<List<long>> Numbers(ConnectionNode node, DeviceId door) => [.. (await EventsAsync(node, door)).Select(e => e.Number)];

    private static Task<HostInfo> HostAsync(ConnectionNode node, Guid hostId, Func<HostInfo, bool> condition, string because) =>
        Eventually.UntilAsync(() => Host(node, hostId) is { } host && condition(host) ? host : null, _wait, because, ct: Ct);

    private static HostInfo? Host(ConnectionNode node, Guid hostId) =>
        node.Services.GetRequiredService<IHostRegistry>().All.FirstOrDefault(h => h.Id.Value == hostId);

    private static async Task PollAsync(Func<Task<bool>> condition, string because)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (!await condition())
        {
            if (TimeProvider.System.GetElapsedTime(started) > _wait)
            {
                throw new TimeoutException(because);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, Ct);
        }
    }

    /// <summary>
    /// What happened to the hosts and connections, in order, and where they are now: which step of a failover is missing (link
    /// lost, moved to the backup, started there, connected) shows here, as none of them is a warning.
    /// </summary>
    private static string Trail(ConnectionNode node) => string.Join(Environment.NewLine,
    [
        .. node.Logs.Entries.Where(e => e.EventId is SessionOpened or LinkLost or StateChanged or FailedOver)
            .TakeLast(60)
            .Select(e => string.Create(CultureInfo.InvariantCulture, $"{e.At:HH:mm:ss.fff} {e.EventId} {e.RenderedMessage}")),
        .. node.Services.GetRequiredService<IHostRegistry>().All
            .Select(h => $"Now: host {h.Id.Value:D} ({h.Name.Default}) {h.State}, connections [{string.Join(", ", h.Connections.Select(c => c.Value.ToString("D")))}]"),
    ]);

    /// <summary>Runs the test body; a failure carries the node's warnings, its hosts' and connections' history and the host programs' output.</summary>
    private static async Task Diagnosed(ConnectionNode node, IReadOnlyList<RemoteHostProcess> hosts, Func<Task> body)
    {
        try
        {
            await body();
        }
        catch (Exception ex) when (ex is ShouldAssertException or TimeoutException or Watchpoint.Testing.TestAssertionException)
        {
            var output = string.Join(Environment.NewLine, hosts.Select((h, i) => $"Host {i.ToString(CultureInfo.InvariantCulture)} ({(h.HasExited ? "exited" : "running")}):"
                + Environment.NewLine + h.Output));
            throw new InvalidOperationException(ex.Message + Environment.NewLine + "Node problems:" + Environment.NewLine + node.Problems()
                + Environment.NewLine + "Hosts and connections:" + Environment.NewLine + Trail(node) + Environment.NewLine + output, ex);
        }
    }
}
