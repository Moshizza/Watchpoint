using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Collectors;
using Watchpoint.Host.Modules;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Integrations;

/// <summary>Connections end to end (spec IRT §15, IRT-I-005…013): real PostgreSQL, NATS, the simulator and a test connector.</summary>
[Trait("layer", "I")]
[Trait("spec", "IRT")]
public sealed class ConnectionIntegrationTests(PostgresContainerFixture postgres)
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IRT_I_005_Connection_create_start_connected_devices_imported()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "i005", Ct);
        await Diagnosed(node, () => I005(node));
    }

    private static async Task I005(ConnectionNode node)
    {
        using var http = node.Http();

        var created = await http.PostAsJsonAsync("api/v1/connections", new
        {
            name = "Simulator",
            packageId = SimulatorPackage.Id,
            serverType = "sim.server",
            settings = new { profile = "office", doors = 4, areas = 1, zonesPerArea = 2, seed = 7, activity = "busy" },
            locationId = node.Root.Value,
            autoImport = true,
            startNow = true,
        }, Ct);

        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var id = ConnectionId.From(Guid.Parse(JsonNode.Parse(await created.Content.ReadAsStringAsync(Ct))!["id"]!.GetValue<string>()));
        await Eventually.UntilAsync(() => node.Connections.GetStatus(id).State == ConnectionState.Connected, _wait, "connected", ct: Ct);
        var devices = await Eventually.UntilAsync(() =>
            node.Registry.QueryDevices(new DeviceQuery(), new PageRequest(PageRequest.MaxLimit)).Items is { Count: > 0 } items ? items : null, _wait, "devices imported", ct: Ct);
        devices.ShouldAllBe(d => d.LocationId == node.Root && !d.Orphaned);
        node.Registry.GetServersOfConnection(id).ShouldNotBeEmpty();

        // States flow: property records of the imported devices reach the log.
        var ids = devices.Select(d => d.Id).ToHashSet();
        await PollAsync(async () => (await node.ReadLogAsync(Ct)).Any(r => r.Envelope.Kind == RecordKinds.Property && r.Envelope.Dev is { } d && ids.Contains(d)),
            _wait, "properties are ingested", Ct);
        // The ingest has the records in the log before it returns, and the counter is added to after that.
        var api = await PollAsync(async () =>
        {
            var answer = JsonNode.Parse(await http.GetStringAsync($"api/v1/connections/{id.Value:D}", Ct))!;
            return answer["status"]!["counters"]!["observationsAccepted"]!.GetValue<long>() > 0 ? answer : null;
        }, _wait, "observations are counted", Ct);
        api["status"]!["state"]!.GetValue<string>().ShouldBe("connected");

        // Changes need a desktop token with the configuration permission (IRT §10, API §5.2–§5.3).
        using var anonymous = new HttpClient { BaseAddress = node.BaseAddress };
        (await anonymous.PostAsync($"api/v1/connections/{id.Value:D}/stop", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task IRT_I_023_A_connection_is_deleted_with_its_devices_or_not_at_all()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "i023", Ct);
        await Diagnosed(node, async () =>
        {
            using var http = node.Http();
            var id = await CreateSimulatorAsync(node, http);
            var servers = await Eventually.UntilAsync(() => node.Registry.GetServersOfConnection(id) is { Count: > 0 } s ? s : null, _wait, "servers imported", ct: Ct);
            await Eventually.UntilAsync(() => node.Connections.GetStatus(id).Inventory is null && Devices(node, servers) > 0, _wait, "devices imported", ct: Ct);
            var devices = Devices(node, servers);

            // One discovered device of this connection, and one of another.
            await ExecuteAsync(node, "INSERT INTO wp_registry.discovered_items (connection_id, native_id, kind, server_native_id, type_id, type_version, vendor_name, vendor_attributes, status, first_seen, last_seen)"
                + $" SELECT c, 'new', 'device', 'srv', 'ac.door', '1.0.0', 'New door', '{{}}', 'new', now(), now() FROM unnest(ARRAY['{id.Value}', '{Guid.CreateVersion7()}']::uuid[]) c");

            // The last write of the deletion fails, after those of the registry.
            await ExecuteAsync(node, "CREATE FUNCTION public.refuse() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'refused by the test'; END $$");
            await ExecuteAsync(node, "CREATE TRIGGER refuse BEFORE DELETE ON wp_integrations.connections FOR EACH ROW EXECUTE FUNCTION public.refuse()");
            (await http.DeleteAsync($"api/v1/connections/{id.Value:D}?deleteDevices=true", Ct)).StatusCode.ShouldBe(HttpStatusCode.InternalServerError);

            Devices(node, servers).ShouldBe(devices);
            (await CountAsync(node, "SELECT count(*) FROM wp_registry.devices")).ShouldBe(devices);
            (await CountAsync(node, "SELECT count(*) FROM wp_registry.discovered_items")).ShouldBe(2);
            await Eventually.UntilAsync(() => node.Connections.GetStatus(id).State == ConnectionState.Connected, _wait, "it runs again", ct: Ct);

            // The same deletion again; a registry that went back to what it was takes other writes.
            await ExecuteAsync(node, "DROP TRIGGER refuse ON wp_integrations.connections");
            (await http.DeleteAsync($"api/v1/connections/{id.Value:D}?deleteDevices=true", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
            Devices(node, servers).ShouldBe(0);
            (await CountAsync(node, "SELECT (SELECT count(*) FROM wp_registry.devices) + (SELECT count(*) FROM wp_registry.servers) + (SELECT count(*) FROM wp_registry.device_links)"
                + " + (SELECT count(*) FROM wp_integrations.connections)")).ShouldBe(0);
            (await CountAsync(node, $"SELECT count(*) FROM wp_registry.discovered_items WHERE connection_id = '{id.Value}'")).ShouldBe(0);
            (await CountAsync(node, "SELECT count(*) FROM wp_registry.discovered_items")).ShouldBe(1, "that of the other connection stays");
            node.Registry.Revision.ShouldBe(await CountAsync(node, "SELECT value FROM wp_registry.revision"));
        });
    }

    [Fact]
    public async Task IRT_I_027_A_connection_that_has_devices_says_what_goes_and_old_devices_without_one_can_be_removed()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "i027", Ct);
        await Diagnosed(node, async () =>
        {
            using var http = node.Http();
            var id = await CreateSimulatorAsync(node, http);
            var servers = await Eventually.UntilAsync(() => node.Registry.GetServersOfConnection(id) is { Count: > 0 } s ? s : null, _wait, "servers imported", ct: Ct);
            await Eventually.UntilAsync(() => node.Connections.GetStatus(id).Inventory is null && Devices(node, servers) > 0, _wait, "devices imported", ct: Ct);
            var devices = Devices(node, servers);

            var goes = JsonNode.Parse(await http.GetStringAsync($"api/v1/connections/{id.Value:D}/deletion", Ct))!;
            goes["servers"]!.GetValue<int>().ShouldBe(servers.Count);
            goes["devices"]!.GetValue<int>().ShouldBe(devices);
            goes["uses"]!["count"]!.GetValue<int>().ShouldBe(0);
            (await http.GetAsync($"api/v1/connections/{Guid.CreateVersion7():D}/deletion", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

            using var refused = await http.DeleteAsync($"api/v1/connections/{id.Value:D}", Ct);
            refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            var problem = JsonNode.Parse(await refused.Content.ReadAsStringAsync(Ct))!;
            problem["code"]!.GetValue<string>().ShouldBe(IntegrationErrors.ConnectionNotEmpty);
            problem["args"]!["devices"]!.GetValue<int>().ShouldBe(devices);
            node.Connections.GetStatus(id).State.ShouldBe(ConnectionState.Connected);

            // From before this rule: the connection went, its devices stayed. The API of the registry takes them away.
            (await node.Connections.StopAsync(id, new ChangeContext(null, "test"), Ct)).IsSuccess.ShouldBeTrue();
            await ExecuteAsync(node, $"DELETE FROM wp_integrations.connections WHERE id = '{id.Value}'");
            foreach (var server in servers.OrderByDescending(s => s.ParentId is null ? 0 : 1))
            {
                using var removed = await http.PostAsJsonAsync("api/v1/registry/batch", new { changes = new[] { new { op = "deleteServer", id = server.Id.Value, deleteDevices = true } } }, Ct);
                removed.StatusCode.ShouldBe(HttpStatusCode.OK, await removed.Content.ReadAsStringAsync(Ct));
            }

            (await CountAsync(node, "SELECT (SELECT count(*) FROM wp_registry.devices) + (SELECT count(*) FROM wp_registry.servers)")).ShouldBe(0);
        });
    }

    [Fact]
    public async Task IRT_I_028_A_deletion_and_a_publish_of_another_node_that_wait_for_each_other_end_with_a_conflict_and_nothing_half_done()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "i028", Ct);
        await Diagnosed(node, async () =>
        {
            using var http = node.Http();
            var id = await CreateSimulatorAsync(node, http);
            var servers = await Eventually.UntilAsync(() => node.Registry.GetServersOfConnection(id) is { Count: > 0 } s ? s : null, _wait, "servers imported", ct: Ct);
            await Eventually.UntilAsync(() => node.Connections.GetStatus(id).Inventory is null && Devices(node, servers) > 0, _wait, "devices imported", ct: Ct);
            var devices = Devices(node, servers);
            await ExecuteAsync(node, "INSERT INTO wp_registry.discovered_items (connection_id, native_id, kind, server_native_id, type_id, type_version, vendor_name, vendor_attributes, status, first_seen, last_seen)"
                + $" VALUES ('{id.Value}', 'new', 'device', 'srv', 'ac.door', '1.0.0', 'New door', '{{}}', 'new', now(), now())");
            const string lockRegistry = "SELECT value FROM wp_registry.revision FOR UPDATE";
            var lockRows = $"SELECT native_id FROM wp_registry.discovered_items WHERE connection_id = '{id.Value}' FOR UPDATE";
            Task WaitingAsync(string because) => Eventually.UntilAsync(async () =>
                await CountAsync(node, "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0, _wait, because, ct: Ct);

            // The page here: it has the discovered devices, and the publish of the other node has the registry.
            await using (var other = await OtherAsync())
            {
                await RunAsync(other, lockRegistry);
                var deleting = http.DeleteAsync($"api/v1/connections/{id.Value:D}?deleteDevices=true", Ct);
                await WaitingAsync("the deletion waits for the registry");
                await RunAsync(other, lockRows); // goes on as soon as the deletion has given up

                using var refused = await deleting;
                refused.StatusCode.ShouldBe(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync(Ct));
                JsonNode.Parse(await refused.Content.ReadAsStringAsync(Ct))!["code"]!.GetValue<string>().ShouldBe(RegistryErrors.WriteBusy().Code.Value);
            }

            Devices(node, servers).ShouldBe(devices);
            (await CountAsync(node, "SELECT (SELECT count(*) FROM wp_registry.discovered_items) + (SELECT count(*) FROM wp_integrations.connections)")).ShouldBe(2);
            await Eventually.UntilAsync(() => node.Connections.GetStatus(id).State == ConnectionState.Connected, _wait, "it runs again", ct: Ct);

            // The publish here: it has the registry, and the deletion of the other node has the discovered devices.
            var writer = node.Services.GetRequiredService<IRegistryTransactionalWriter>();
            await using (var other = await OtherAsync())
            await using (var publish = await OtherAsync())
            {
                await RunAsync(other, lockRows);
                (await writer.CountOfConnectionAsync(id, publish.Connection!, publish, Ct)).Value.Devices.ShouldBe(devices);
                var waiting = RunAsync(other, lockRegistry);
                await WaitingAsync("the other deletion waits for the registry");
                (await writer.DeleteDiscoveredAsync(id, publish.Connection!, publish, Ct)).Error.Code.ShouldBe(RegistryErrors.WriteBusy().Code);
                await publish.RollbackAsync(Ct);
                await waiting;
            }

            (await http.DeleteAsync($"api/v1/connections/{id.Value:D}?deleteDevices=true", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        });

        // Another node, which never is the one that the database ends.
        async Task<NpgsqlTransaction> OtherAsync()
        {
            var connection = new NpgsqlConnection(node.Database.ConnectionString);
            await connection.OpenAsync(Ct);
            return await connection.BeginTransactionAsync(Ct);
        }

        static async Task RunAsync(NpgsqlTransaction transaction, string sql)
        {
            await using var command = new NpgsqlCommand("SET LOCAL deadlock_timeout = '1min'; " + sql, transaction.Connection, transaction);
            await command.ExecuteNonQueryAsync(Ct);
        }
    }

    [Fact]
    public async Task IRT_I_026_A_part_of_an_import_that_waits_for_the_deletion_of_its_connection_writes_nothing()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "i026", Ct);
        await Diagnosed(node, async () =>
        {
            using var http = node.Http();
            var id = await CreateSimulatorAsync(node, http, startNow: false);
            var revision = node.Registry.Revision;

            // Another node deletes the connection: it has the registry, and this node does not know of it.
            await using var other = new NpgsqlConnection(node.Database.ConnectionString);
            await other.OpenAsync(Ct);
            await using var deletion = await other.BeginTransactionAsync(Ct);
            async Task OtherAsync(string sql)
            {
                await using var command = new NpgsqlCommand(sql, other, deletion);
                await command.ExecuteNonQueryAsync(Ct);
            }

            await OtherAsync("SELECT value FROM wp_registry.revision FOR UPDATE");
            var type = new TypeRef(TypeId.FromTrusted("generic.server"), SemVersion.Parse("1.0.0").Value);
            var import = node.Services.GetRequiredService<IInventoryReconciler>().ReconcileAsync(id,
                new InventoryReport([new InventoryServer("srv", null, type, "Server", new Dictionary<string, WpValue>())], [], IsComplete: true), new ReconcileOptions(true, node.Root), Ct);
            await Eventually.UntilAsync(async () => await CountAsync(node, "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0, _wait,
                "the import waits for the registry", ct: Ct);
            await OtherAsync($"DELETE FROM wp_integrations.connections WHERE id = '{id.Value}'");
            await deletion.CommitAsync(Ct);

            (await import).Error.Code.Value.ShouldBe("registry.connection.not_found");
            node.Registry.Revision.ShouldBe(revision);
            (await CountAsync(node, "SELECT (SELECT count(*) FROM wp_registry.servers) + (SELECT count(*) FROM wp_registry.discovered_items)")).ShouldBe(0);
        });
    }

    [Fact]
    public async Task IRT_I_024_Every_reference_between_tables_has_an_index()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "i024", Ct);
        await using var connection = new NpgsqlConnection(node.Database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("""
            SELECT c.conrelid::regclass || ' ' || c.conname FROM pg_constraint c
            WHERE c.contype = 'f' AND c.connamespace::regnamespace::text IN ('wp_registry', 'wp_integrations')
              AND NOT EXISTS (SELECT 1 FROM pg_index i WHERE i.indrelid = c.conrelid AND i.indpred IS NULL AND i.indkey[0] = c.conkey[1])
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var missing = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            missing.Add(reader.GetString(0));
        }

        missing.ShouldBeEmpty("a delete reads the whole table once for each row it deletes");
    }

    private static async Task<ConnectionId> CreateSimulatorAsync(ConnectionNode node, HttpClient http, bool startNow = true)
    {
        var created = await http.PostAsJsonAsync("api/v1/connections", new
        {
            name = "Simulator",
            packageId = SimulatorPackage.Id,
            serverType = "sim.server",
            settings = new { profile = "office", doors = 4, areas = 1, zonesPerArea = 2, seed = 7 },
            locationId = node.Root.Value,
            autoImport = true,
            startNow,
        }, Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        return ConnectionId.From(Guid.Parse(JsonNode.Parse(await created.Content.ReadAsStringAsync(Ct))!["id"]!.GetValue<string>()));
    }

    private static int Devices(ConnectionNode node, IReadOnlyList<Server> servers) =>
        node.Registry.QueryDevices(new DeviceQuery([.. servers.Select(s => s.Id)]), new PageRequest(PageRequest.MaxLimit)).Items.Count;

    private static async Task ExecuteAsync(ConnectionNode node, string sql)
    {
        await using var connection = new NpgsqlConnection(node.Database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<long> CountAsync(ConnectionNode node, string sql)
    {
        await using var connection = new NpgsqlConnection(node.Database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    [Fact]
    public async Task IRT_I_006_Secrets_stored_encrypted_and_readable_by_connector()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "i006", Ct);
        const string password = "Relay-Pa55word-2026";

        var id = (await node.Connections.CreateAsync(Relay(node, password, startNow: false), Context, Ct)).Value;

        var secrets = await node.ScalarAsync<string>("SELECT secrets::text FROM wp_integrations.connections WHERE id = @id", Ct, ("id", id.Value));
        var secretId = Guid.Parse(JsonNode.Parse(secrets!)!["password"]!.GetValue<string>());
        var ciphertext = await node.ScalarAsync<byte[]>("SELECT ciphertext FROM wp_secrets.secrets WHERE id = @id", Ct, ("id", secretId));
        ciphertext.ShouldNotBeNull().Length.ShouldBeGreaterThan(0);
        Contains(ciphertext, System.Text.Encoding.UTF8.GetBytes(password)).ShouldBeFalse("stored encrypted");
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_integrations.connections WHERE settings::text LIKE @p OR secrets::text LIKE @p", Ct, ("p", "%" + password + "%")))
            .ShouldBe(0);

        // The connector reads the stored secret (the test uses the connection's secrets, none given).
        var test = new TestConnectionRequest(PackageId.FromTrusted(RelayPackage.Id), null, RelayPackage.ServerType,
            JsonSerializer.SerializeToElement(new { expectedPassword = password }), new Dictionary<string, string>(), id);
        (await node.Connections.TestAsync(test, Ct)).Success.ShouldBeTrue();
        (await node.Connections.TestAsync(test with { Settings = JsonSerializer.SerializeToElement(new { expectedPassword = "other" }) }, Ct)).Success.ShouldBeFalse();
        node.Logs.Entries.ShouldAllBe(e => !e.RenderedMessage.Contains(password, StringComparison.Ordinal));
    }

    [Fact]
    public async Task IRT_I_007_Restart_node_restarts_connections_and_keeps_cursors()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "i007", Ct);
        var id = (await node.Connections.CreateAsync(Relay(node, "Relay-Pa55word-2026"), Context, Ct)).Value;
        await PollAsync(async () => Cursor(await node.StoreValueAsync(id, "cursor", Ct)) == 5, _wait, "first run reported 1…5", Ct);

        await node.RestartAsync(Ct);

        await Eventually.UntilAsync(() => node.Connections.GetStatus(id).State == ConnectionState.Connected, _wait, "restarted at the Connections phase", ct: Ct);
        await PollAsync(async () => Cursor(await node.StoreValueAsync(id, "cursor", Ct)) == 10, _wait, "second run continued from the cursor", Ct);
        var door = node.Registry.QueryDevices(new DeviceQuery(), new PageRequest(10)).Items.Single(d => d.NativeId == "door-1");
        var events = (await node.ReadLogAsync(Ct)).Where(r => r.Envelope.Kind == RecordKinds.Event && r.Envelope.Dev == door.Id)
            .Select(r => (long)(r.Envelope.Src!.Value - DateTimeOffset.UnixEpoch).TotalSeconds).Order().ToList();
        events.ShouldBe([1, 2, 3, 4, 5, 6, 7, 8, 9, 10], "no duplicate, no gap");
    }

    /// <summary>The cursor is not stored after the flush; then the connection goes on: in the node started again, in another one, or by hand.</summary>
    [Theory]
    [InlineData("restart")]
    [InlineData("other")]
    [InlineData("hand")]
    public async Task IRT_I_029_A_connection_that_ends_between_the_flush_and_the_cursor_records_no_event_twice(string how)
    {
        // The log itself knows its ids for 2 minutes; here it has forgotten them when the node comes back.
        var window = TimeSpan.FromSeconds(3);
        await using var node = await ConnectionNode.StartAsync(postgres, "i029-" + how, new NodeOptions([], new Dictionary<string, string?>(), null,
            services => ((PipelineOptions)services.Last(s => s.ServiceType == typeof(PipelineOptions)).ImplementationInstance!).DuplicateWindow = window), Ct);
        await node.ScalarAsync<object>("""
            CREATE FUNCTION wp_integrations.no_cursor() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'the node ends here'; END $$;
            CREATE TRIGGER no_cursor BEFORE INSERT OR UPDATE ON wp_integrations.connection_store FOR EACH ROW WHEN (NEW.key = 'cursor') EXECUTE FUNCTION wp_integrations.no_cursor();
            """, Ct);
        var id = (await node.Connections.CreateAsync(Relay(node, "Relay-Pa55word-2026"), Context, Ct)).Value;
        await PollAsync(async () => (await EventsAsync(node)).Count == 5, _wait, "the events are in the log", Ct);
        (await node.StoreValueAsync(id, "cursor", Ct)).ShouldBeNull();

        // What a killed node leaves: the events in the log, and no cursor behind them.
        async Task AfterwardsAsync()
        {
            await node.ScalarAsync<object>("DROP TRIGGER no_cursor ON wp_integrations.connection_store", Ct);
            await Task.Delay(window, TimeProvider.System, Ct);
        }

        ConnectionNode? other = null;
        switch (how)
        {
            case "restart":
                await node.CrashAsync(Ct);
                await AfterwardsAsync();
                await node.StartAgainAsync(Ct);
                break;
            case "other":
                await node.CrashAsync(Ct);
                await AfterwardsAsync();
                other = await node.StartAnotherAsync(Ct);
                break;
            default:
                await AfterwardsAsync();
                (await node.Connections.RestartAsync(id, new ChangeContext(null, "test"), Ct)).IsSuccess.ShouldBeTrue();
                break;
        }

        await using var _ = other;
        await PollAsync(async () => Cursor(await node.StoreValueAsync(id, "cursor", Ct)) == 5, _wait, "read and reported again", Ct);
        var events = await EventsAsync(other ?? node);
        events.Select(r => (long)(r.Envelope.Src!.Value - DateTimeOffset.UnixEpoch).TotalSeconds).Order().ShouldBe([1, 2, 3, 4, 5]);

        static async Task<List<LogRecord>> EventsAsync(ConnectionNode node) =>
            [.. (await node.ReadLogAsync(Ct)).Where(r => r.Envelope.Kind == RecordKinds.Event)];
    }

    [Fact]
    public async Task IRT_I_008_Connection_store_survives_restart()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "i008", Ct);
        var id = (await node.Connections.CreateAsync(Relay(node, "Relay-Pa55word-2026"), Context, Ct)).Value;
        await PollAsync(async () => Starts(await node.StoreValueAsync(id, "starts", Ct)) == 1, _wait, "the first start counted", Ct);

        await node.RestartAsync(Ct);

        await PollAsync(async () => Starts(await node.StoreValueAsync(id, "starts", Ct)) == 2, _wait, "the count survived and was incremented", Ct);
        node.Connections.Get(id).Value.Enabled.ShouldBeTrue();
    }

    [Fact]
    public async Task IRT_I_009_Command_through_channel_reaches_simulator()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "i009", Ct);
        var id = (await node.Connections.CreateAsync(Simulator(node), Context, Ct)).Value;
        var door = await Eventually.UntilAsync(() =>
            node.Registry.QueryDevices(new DeviceQuery(Types: [TypeId.FromTrusted("ac.door")]), new PageRequest(10)).Items is { Count: > 0 } doors ? doors[0] : null, _wait, "a door imported", ct: Ct);
        await Eventually.UntilAsync(() => node.Connections.GetStatus(id).State == ConnectionState.Connected, _wait, "connected", ct: Ct);
        var server = node.Registry.GetServer(door.ServerId).Value;
        var channel = node.Services.GetRequiredService<IConnectionCommandChannel>();
        var command = new ConnectorCommand(Guid.CreateVersion7(), new DeviceHandle(new DeviceKey(server.NativeId, door.NativeId), "ac.door", "1.0.0",
            new Dictionary<string, WpValue>(), []), "openable.open", new Dictionary<string, WpValue> { ["duration"] = WpValue.Int(5) },
            DateTimeOffset.UtcNow.AddSeconds(30), 1, CommandPriority.Normal);

        var result = await PollAsync(async () =>
            await channel.ExecuteAsync(id, command, Ct) is { Outcome: CommandOutcome.Succeeded } succeeded ? succeeded : null, _wait, "the door opens", Ct);

        result.Outcome.ShouldBe(CommandOutcome.Succeeded);
        node.Connections.GetStatus(id).Counters.CommandsSucceeded.ShouldBeGreaterThanOrEqualTo(1);
        await PollAsync(async () => (await node.ReadLogAsync(Ct)).Any(r => r.Envelope.Kind == RecordKinds.Event && r.Envelope.Dev == door.Id
            && r.Envelope.Body.GetProperty("path").GetString() == "openable.opened"), _wait, "the simulator's event is logged", Ct);
    }

    [Fact]
    public async Task IRT_I_010_Stop_connection_makes_devices_stale()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "i010", Ct);
        await Diagnosed(node, () => I010(node));
    }

    private static async Task I010(ConnectionNode node)
    {
        var id = (await node.Connections.CreateAsync(Simulator(node), Context, Ct)).Value;
        await Eventually.UntilAsync(() => node.Registry.GetServersOfConnection(id).Any(s => s.ParentId is null), _wait, "imported", ct: Ct);
        await Eventually.UntilAsync(() => node.Connections.GetStatus(id).State == ConnectionState.Connected, _wait, "connected", ct: Ct);
        var root = node.Registry.GetServersOfConnection(id).Single(s => s.ParentId is null);
        using var http = node.Http();

        var stopped = await http.PostAsync($"api/v1/connections/{id.Value:D}/stop", null, Ct);

        stopped.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonNode.Parse(await stopped.Content.ReadAsStringAsync(Ct))!["status"]!["state"]!.GetValue<string>().ShouldBe("disabled");
        await PollAsync(async () => (await node.ReadLogAsync(Ct)).Any(r => r.Envelope.Kind == RecordKinds.Health && r.Envelope.Srv == root.Id
            && r.Envelope.Body.GetProperty("connectivity").GetString() == "unknown"), _wait, "the root server is unknown, its devices stale", Ct);
    }

    [Fact]
    public async Task IRT_I_011_Inbound_webhook_end_to_end()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "i011", Ct);
        const string password = "Relay-Pa55word-2026";
        var id = (await node.Connections.CreateAsync(Relay(node, password), Context, Ct)).Value;
        await PollAsync(async () => Cursor(await node.StoreValueAsync(id, "cursor", Ct)) == 5, _wait, "connected and imported", Ct);
        using var http = node.Http();

        using var refused = new HttpRequestMessage(HttpMethod.Post, $"integrations/{id.Value:D}/events") { Content = new StringContent("{}") };
        refused.Headers.Add("X-Webhook-Token", "wrong");
        (await http.SendAsync(refused, Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        using var accepted = new HttpRequestMessage(HttpMethod.Post, $"integrations/{id.Value:D}/events") { Content = new StringContent("{}") };
        accepted.Headers.Add("X-Webhook-Token", password);
        (await http.SendAsync(accepted, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var door = node.Registry.QueryDevices(new DeviceQuery(), new PageRequest(10)).Items.Single(d => d.NativeId == "door-1");
        (await node.ReadLogAsync(Ct)).Count(r => r.Envelope.Kind == RecordKinds.Event && r.Envelope.Dev == door.Id && r.Envelope.Src == RelayPackage.WebhookEventTime)
            .ShouldBe(1, "flushed before the webhook answered");
    }

    [Fact]
    public async Task IRT_I_012_Connection_events_timeline_API()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "i012", Ct);
        var settings = JsonSerializer.SerializeToElement(new { failStarts = 1 });
        var id = (await node.Connections.CreateAsync(Relay(node, "Relay-Pa55word-2026") with { Settings = settings }, Context, Ct)).Value;
        await Eventually.UntilAsync(() => node.Connections.GetStatus(id).State == ConnectionState.Connected, _wait, "connected after one restart", ct: Ct);
        using var http = node.Http();

        var timeline = await PollAsync(async () =>
        {
            var items = JsonNode.Parse(await http.GetStringAsync($"api/v1/connections/{id.Value:D}/events", Ct))!["items"]!.AsArray();
            return items.Count >= 4 ? items : null;
        }, _wait, "the timeline is recorded", Ct);

        timeline.Select(e => e!["state"]!.GetValue<string>()).ShouldBe(["starting", "faulted", "starting", "connected"]);
        var faulted = timeline[1]!["reason"]!;
        faulted["key"]!.GetValue<string>().ShouldBe("irt.connection.faulted");
        faulted["args"]!["exception"]!.GetValue<string>().ShouldBe("InvalidOperationException");
        timeline.Select(e => DateTimeOffset.Parse(e!["at"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture)).ShouldBeInOrder();
        node.Connections.GetStatus(id).RestartCount.ShouldBe(1);
    }

    [Fact]
    public async Task IRT_I_013_First_report_of_a_device_created_after_connect_reaches_the_state()
    {
        var options = new NodeOptions([new StateModule()], new Dictionary<string, string?>(), null);
        await using var node = await ConnectionNode.StartAsync(postgres, "i013", options, Ct);
        await Diagnosed(node, () => I013(node));
    }

    private static async Task I013(ConnectionNode node)
    {
        const string password = "Relay-Pa55word-2026";
        var id = (await node.Connections.CreateAsync(Relay(node, password), Context, Ct)).Value;

        // Well past connect: the first reconcile and map rebuild are done (the connector saw door-1 in its map).
        await PollAsync(async () => Cursor(await node.StoreValueAsync(id, "cursor", Ct)) == 5, _wait, "connected and imported", Ct);
        using var http = node.Http();
        using var discover = new HttpRequestMessage(HttpMethod.Post, $"integrations/{id.Value:D}/discover") { Content = new StringContent("{}") };
        discover.Headers.Add("X-Webhook-Token", password);

        (await http.SendAsync(discover, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // The connector reported each of them once, before the inventory that creates the door.
        var door = await Eventually.UntilAsync(() => node.Registry.QueryDevices(new DeviceQuery(), new PageRequest(10)).Items.FirstOrDefault(d => d.NativeId == "door-2"),
            _wait, "door-2 imported", ct: Ct);
        var states = node.Services.GetRequiredService<IStateReader>();
        await Eventually.UntilAsync(() => states.Get(door.Id.Value) is { IsSuccess: true } state
            && state.Value.Properties.TryGetValue(PropertyPath.FromTrusted("doorPosition.position"), out var position) && position.Value == WpValue.Enum("open"),
            _wait, "the first property report reaches STA", ct: Ct);
        await PollAsync(async () =>
        {
            var kinds = (await node.ReadLogAsync(Ct)).Where(r => r.Envelope.Dev == door.Id).Select(r => r.Envelope.Kind).ToHashSet();
            return kinds.Contains(RecordKinds.Event) && kinds.Contains(RecordKinds.Health);
        }, _wait, "the first event and health reports are logged", Ct);
        node.Connections.GetStatus(id).Counters.UnknownDevices.ShouldBe(0);
    }

    [Fact]
    public async Task IRT_I_015_Rows_changed_by_another_node_are_followed_on_PostgreSQL()
    {
        var ownership = new TestWorkOwnership();
        for (var partition = 0; partition < Partitioning.PartitionCount; partition++)
        {
            ownership.Gain(partition, 1);
        }

        var options = new NodeOptions([], new Dictionary<string, string?>(), services => services.AddSingleton<IWorkOwnership>(ownership));
        await using var node = await ConnectionNode.StartAsync(postgres, "i015", options, Ct);
        await Diagnosed(node, async () =>
        {
            var id = (await node.Connections.CreateAsync(Relay(node, "Relay-Pa55word-2026"), Context, Ct)).Value;
            ownership.Gain(id, 2);
            await StateAsync(id, ConnectionState.Connected);

            // Another node writes its rows directly: the first connection is disabled, a second one appears and is taken over.
            var other = ConnectionId.New();
            await SqlAsync("UPDATE wp_integrations.connections SET enabled = false, row_version = row_version + 1 WHERE id = @id", id);
            await StateAsync(id, ConnectionState.Disabled);
            await node.ScalarAsync<object>("""
                INSERT INTO wp_integrations.connections SELECT (jsonb_populate_record(c, jsonb_build_object('id', @other, 'enabled', true, 'row_version', 1))).*
                FROM wp_integrations.connections c WHERE id = @id
                """, Ct, ("id", id.Value), ("other", other.Value));
            await Eventually.UntilAsync(() => ownership.Declared.SequenceEqual([other]), _wait, "the new connection is declared", ct: Ct);
            node.Connections.Get(other).Value.Settings.GetRawText().ShouldBe(node.Connections.Get(id).Value.Settings.GetRawText());

            await SqlAsync("DELETE FROM wp_integrations.connections WHERE id = @id", id);
            await Eventually.UntilAsync(() => !node.Connections.Get(id).IsSuccess, _wait, "the deleted connection is gone", ct: Ct);
        });

        Task SqlAsync(string sql, ConnectionId id) => node.ScalarAsync<object>(sql, Ct, ("id", id.Value));

        Task StateAsync(ConnectionId id, ConnectionState state) =>
            Eventually.UntilAsync(() => node.Connections.GetStatus(id).State == state, _wait, state.ToString(), ct: Ct);
    }

    [Fact]
    public async Task IRT_I_021_A_version_uploaded_on_one_node_runs_a_connection_on_another()
    {
        var (ownsA, ownsB) = (new TestWorkOwnership(), new TestWorkOwnership());
        for (var partition = 0; partition < Partitioning.PartitionCount; partition++)
        {
            ownsB.Gain(partition, 1);
        }

        NodeOptions Options(TestWorkOwnership ownership) => new([], new Dictionary<string, string?>(), services => services.AddSingleton<IWorkOwnership>(ownership));
        await using var a = await ConnectionNode.StartAsync(postgres, "i021", Options(ownsA), Ct);
        await using var b = await a.StartSecondAsync(Options(ownsB), Ct);
        using var key = new TestKey("dev-second");
        key.WriteDevelopmentKey(Path.Combine(a.Data, "integrations", "dev-keys"));
        key.WriteDevelopmentKey(Path.Combine(b.Data, "integrations", "dev-keys"));

        // A second version of the relay, installed by a user: only its upload tells the other node.
        using var http = a.Http();
        using var content = new MultipartFormDataContent { { new ByteArrayContent(RelayPackage.Package("1.1.0").ToWpkg(key)), "file", "relay.wpkg" } };
        using var uploaded = await http.PostAsync("api/v1/packages", content, Ct);
        uploaded.StatusCode.ShouldBe(HttpStatusCode.Created, await uploaded.Content.ReadAsStringAsync(Ct));

        var connection = Relay(a, "Relay-Pa55word-2026") with { PackageVersion = new SemVersion(1, 1, 0) };
        var id = (await a.Connections.CreateAsync(connection, Context, Ct)).Value;
        ownsB.Gain(id, 2);

        await PollAsync(async () => Cursor(await b.StoreValueAsync(id, "cursor", Ct)) == 5, _wait, "the other node runs it", Ct);
        await Eventually.UntilAsync(() => b.Connections.GetStatus(id).State == ConnectionState.Connected, _wait, b.Problems(), ct: Ct);
        b.Connections.GetStatus(id).Counters.UnknownDevices.ShouldBe(0);
    }

    [Fact]
    public async Task IRT_I_014_Protocol_trace_download_of_a_running_connection()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "i014", Ct);
        const string password = "Relay-Pa55word-2026";
        var id = (await node.Connections.CreateAsync(Relay(node, password), Context, Ct)).Value;
        await PollAsync(async () => Cursor(await node.StoreValueAsync(id, "cursor", Ct)) == 5, _wait, "connected and imported", Ct);
        using var http = node.Http();
        var url = $"api/v1/connections/{id.Value:D}/protocol-trace";

        async Task WebhookAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"integrations/{id.Value:D}/events") { Content = new StringContent("{}") };
            request.Headers.Add("X-Webhook-Token", password);
            (await http.SendAsync(request, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        // Off: nothing is kept. Started on the running connection: the next exchange is in the download, without a restart.
        await WebhookAsync();
        (await http.GetStringAsync(url, Ct)).ShouldNotContain("Webhook");
        (await http.PostAsJsonAsync(url, new { duration = "PT10M" }, Ct)).IsSuccessStatusCode.ShouldBeTrue();
        await WebhookAsync();
        using var download = await http.GetAsync(url, Ct);
        download.StatusCode.ShouldBe(HttpStatusCode.OK);
        download.Content.Headers.ContentType!.ToString().ShouldBe("text/plain; charset=utf-8");
        download.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("attachment");
        download.Headers.CacheControl!.NoStore.ShouldBeTrue();
        var text = await download.Content.ReadAsStringAsync(Ct);
        text.Split('\n').Count(l => l.Contains(" Trace Webhook: RECEIVED events token *** basic ", StringComparison.Ordinal)).ShouldBe(1);
        text.ShouldNotContain(password);
        text.ShouldNotContain(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("relay:" + password)));

        // Stopped: what was traced stays for the download, nothing is added.
        (await http.PostAsJsonAsync(url, new { duration = "PT0S" }, Ct)).IsSuccessStatusCode.ShouldBeTrue();
        await WebhookAsync();
        (await http.GetStringAsync(url, Ct)).Split('\n').Count(l => l.Contains("Webhook", StringComparison.Ordinal)).ShouldBe(1);
        node.Connections.GetStatus(id).RestartCount.ShouldBe(0);

        (await http.GetAsync($"api/v1/connections/{Guid.CreateVersion7():D}/protocol-trace", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        using var anonymous = new HttpClient { BaseAddress = node.BaseAddress };
        (await anonymous.GetAsync(url, Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        // The actions a real package declares reach the runtime's contract; a package that declares none has none.
        node.Connections.GetDiagnosticActions(id).Value.ShouldBeEmpty();
        var simulator = (await node.Connections.CreateAsync(Simulator(node) with { StartNow = false }, Context, Ct)).Value;
        var actions = node.Connections.GetDiagnosticActions(simulator).Value;
        actions.Select(a => a.Id).ShouldBe(["injectEvent", "setProperty", "pauseActivity", "resumeActivity", "regenerate"]);
        actions[0].Parameters!.Value.GetProperty("required").EnumerateArray().Select(r => r.GetString()).ShouldBe(["device", "event"]);
        actions[2].Parameters.ShouldBeNull();
    }

    [Fact]
    public async Task HLT_I_011_Health_warns_of_a_silent_connector_and_of_a_flooding_connection_while_it_lasts()
    {
        var options = new NodeOptions([], new Dictionary<string, string?> { ["Connections:SilenceTimeout"] = "PT5S" }, null);
        await using var node = await ConnectionNode.StartAsync(postgres, "hlt011", options, Ct);
        await Diagnosed(node, () => Hlt011(node));
    }

    private static async Task Hlt011(ConnectionNode node)
    {
        const string password = "S3cret-value!";
        using var http = node.Http();
        var id = (await node.Connections.CreateAsync(Relay(node, password), Context, Ct)).Value;
        await Eventually.UntilAsync(() => node.Connections.GetStatus(id).State == ConnectionState.Connected, _wait, "connected", ct: Ct);

        // As the host hands it to health (HLT §5).
        var collector = new IntegrationsCollector(new HealthModule.IntegrationSource(node.Connections, null, TimeProvider.System));
        async Task<(HealthStatus?, string?)> HealthAsync() =>
            (await collector.CollectAsync(TimeProvider.System.GetUtcNow(), Ct)).Single() is var r ? (r.State, r.Message?.Key) : default;
        Task SaysAsync(HealthStatus status, string? text) => PollAsync(async () => await HealthAsync() == (status, text), _wait, $"{status} {text}", Ct);

        await SaysAsync(HealthStatus.Warning, "health.messages.connectionSilent");

        // The connector says something again.
        using (var request = new HttpRequestMessage(HttpMethod.Post, $"integrations/{id.Value:D}/events") { Content = new StringContent("{}") })
        {
            request.Headers.Add("X-Webhook-Token", password);
            (await http.SendAsync(request, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        await SaysAsync(HealthStatus.Ok, null);

        // The signal of the ingest, as it gives it (PIP §8).
        var ingest = node.Services.GetServices<IIngestFloodingListener>().ToList();
        ingest.ForEach(l => l.OnFloodingChanged(id, flooding: true, pending: 100_000));
        await SaysAsync(HealthStatus.Warning, "health.messages.connectionFlooding");
        ingest.ForEach(l => l.OnFloodingChanged(id, flooding: false, pending: 0));
        await PollAsync(async () => (await HealthAsync()).Item2 != "health.messages.connectionFlooding", _wait, "the flood is over", Ct);
    }

    internal static ChangeContext Context { get; } = new(null, "test");

    /// <summary>Runs the test body; a failed assertion carries the node's warnings and errors.</summary>
    private static async Task Diagnosed(ConnectionNode node, Func<Task> body)
    {
        try
        {
            await body();
        }
        catch (Exception ex) when (ex is Watchpoint.Testing.TestAssertionException or ShouldAssertException)
        {
            throw new Watchpoint.Testing.TestAssertionException(ex.Message + Environment.NewLine + "Node problems:" + Environment.NewLine + node.Problems(), ex);
        }
    }

    internal static NewConnection Relay(ConnectionNode node, string password, bool startNow = true) => new(
        Watchpoint.Kernel.Text.LocalizedName.Of("Relay"), PackageId.FromTrusted(RelayPackage.Id), null, RelayPackage.ServerType,
        JsonSerializer.SerializeToElement(new { }), new Dictionary<string, string> { ["password"] = password }, node.Root, AutoImport: true, StartNow: startNow);

    private static NewConnection Simulator(ConnectionNode node) => new(
        Watchpoint.Kernel.Text.LocalizedName.Of("Simulator"), PackageId.FromTrusted(SimulatorPackage.Id), null, "sim.server",
        JsonSerializer.SerializeToElement(new { profile = "office", doors = 2, areas = 1, zonesPerArea = 1, seed = 3, commandLatency = "PT0S" }),
        new Dictionary<string, string>(), node.Root, AutoImport: true, StartNow: true);

    /// <summary>Polls an asynchronous condition (bounded, real time).</summary>
    private static async Task PollAsync(Func<Task<bool>> condition, TimeSpan timeout, string because, CancellationToken ct) =>
        await PollAsync(async () => await condition() ? string.Empty : null, timeout, because, ct);

    private static async Task<T> PollAsync<T>(Func<Task<T?>> probe, TimeSpan timeout, string because, CancellationToken ct)
        where T : class
    {
        var started = TimeProvider.System.GetTimestamp();
        while (true)
        {
            if (await probe() is { } value)
            {
                return value;
            }

            if (TimeProvider.System.GetElapsedTime(started) >= timeout)
            {
                throw new Watchpoint.Testing.TestAssertionException($"Timed out after {timeout.TotalSeconds:0} s: {because}.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), TimeProvider.System, ct);
        }
    }

    private static long Cursor(byte[]? value) => value is { Length: 8 } ? BitConverter.ToInt64(value) : 0;

    private static int Starts(byte[]? value) => value is { Length: 4 } ? BitConverter.ToInt32(value) : 0;

    private static bool Contains(byte[] haystack, byte[] needle) =>
        haystack.AsSpan().IndexOf(needle) >= 0;
}
