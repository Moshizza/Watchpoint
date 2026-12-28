using System.Net;
using System.Text.Json.Nodes;
using Npgsql;
using Shouldly;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>The whole host becomes the first node of a cluster (spec CLU §4.3): every module goes on with the log it had.</summary>
[Trait("layer", "I")]
[Trait("spec", "CLU")]
[Collection(SerialHostProcesses.Name)]
public sealed class FirstNodeHostTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_I_028_A_whole_node_becomes_the_first_one_of_a_cluster()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(FirstNodeHostTests), Ct);
        var data = HostProcess.NewDataDirectory("i028");
        try
        {
            Directory.CreateDirectory(Path.Combine(data, "bin"));
            File.Copy(await NatsServerBinary.GetAsync(Ct), Path.Combine(data, "bin", NatsServerBinary.FileName));
            var sections = new Dictionary<string, JsonNode>
            {
                ["Database"] = HostProcess.DatabaseSection(db.ConnectionString),
                ["Nats"] = new JsonObject { ["Mode"] = "Bundled", ["DiskMarginMb"] = 16, ["Port"] = TestPorts.Free(), ["ClusterPort"] = TestPorts.Free() },
                ["Log"] = new JsonObject { ["MaxBytes"] = "1GB" },
            };
            await RunAsync(sections, data, () => Task.CompletedTask);
            var before = await StreamsAsync(db.ConnectionString);
            before.Count.ShouldBe(4);
            before.Values.ShouldAllBe(s => s.Generation == 0 && s.KnownAs == null);

            sections["Cluster"] = new JsonObject { ["Enabled"] = true };
            for (var start = 1; start <= 2; start++)
            {
                await RunAsync(sections, data, async () =>
                {
                    // The same streams for whoever keeps a position in them.
                    await Eventually.UntilAsync(async () => (await StreamsAsync(db.ConnectionString)).Values.All(s => s.KnownAs != null), TimeSpan.FromSeconds(20), "moved", ct: Ct);
                    var after = await StreamsAsync(db.ConnectionString);
                    foreach (var (name, stream) in after)
                    {
                        (stream.Generation, stream.KnownAs).ShouldBe((0, before[name].Created), name);
                        stream.Created.ShouldNotBe(before[name].Created);
                    }

                    // The secrets module has taken over the token; the services that connect only now still get in.
                    File.Exists(Path.Combine(data, "nats", "token")).ShouldBeFalse();
                    await Task.Delay(TimeSpan.FromSeconds(5), TimeProvider.System, Ct);
                    File.Exists(Path.Combine(data, "nats", "token")).ShouldBeFalse("nobody makes another one");
                });
                Directory.Exists(Path.Combine(data, "nats", "store-single")).ShouldBe(start == 1);
            }

            var log = string.Concat(Directory.GetFiles(Path.Combine(data, "logs"), "*", SearchOption.AllDirectories).Select(File.ReadAllText));
            log.ShouldContain("The event log is the one of a cluster now");
            log.ShouldNotContain("Authorization Violation", Case.Insensitive);
            log.ShouldNotContain("fewer copies than there are servers for");
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    private static async Task RunAsync(Dictionary<string, JsonNode> sections, string data, Func<Task> check)
    {
        await using var host = HostProcess.Start("i028", sections, null, data);
        using var http = new HttpClient();
        await Eventually.UntilAsync(
            async () =>
            {
                host.HasExited.ShouldBeFalse(host.StoppedDescription());
                try
                {
                    using var response = await http.GetAsync($"http://127.0.0.1:{host.MainPort}/health/ready", Ct);
                    return response.StatusCode == HttpStatusCode.OK;
                }
                catch (HttpRequestException)
                {
                    return false;
                }
            },
            TimeSpan.FromSeconds(90),
            "ready",
            ct: Ct);
        await check();
        host.RequestStop();
        await host.WaitForExitAsync(Ct);
        host.ExitCode.ShouldBe(0, host.StoppedDescription());
    }

    private static async Task<Dictionary<string, (int Generation, long Created, long? KnownAs)>> StreamsAsync(string connectionString)
    {
        await using var source = NpgsqlDataSource.Create(connectionString);
        await using var command = source.CreateCommand("SELECT stream, generation, created, known_as FROM wp_state.log_streams");
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var streams = new Dictionary<string, (int, long, long?)>(StringComparer.Ordinal);
        while (await reader.ReadAsync(Ct))
        {
            streams[reader.GetString(0)] = (reader.GetInt32(1), reader.GetInt64(2), await reader.IsDBNullAsync(3, Ct) ? null : reader.GetInt64(3));
        }

        return streams;
    }
}
