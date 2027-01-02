using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Npgsql;
using Testcontainers.PostgreSql;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;

namespace Watchpoint.IntegrationTests.Storage;

/// <summary>
/// Two PostgreSQL servers of which the second copies the first, and every commit waits for it. Nobody watches over them: a test does what the tool of ADR-006
/// does, and also what it must never do, such as leaving an old primary running.
/// </summary>
internal sealed class TwoServers : IAsyncDisposable
{
    private readonly INetwork _network = new NetworkBuilder().Build();
    private readonly PostgreSqlContainer _first;
    private readonly IContainer _second;

    private TwoServers()
    {
        // As a server that somebody has set up badly: the node has to see to the waiting itself.
        string[] settings = ["-c", "fsync=off", "-c", "synchronous_commit=off", "-c", "wal_level=replica", "-c", "timescaledb.telemetry_level=off"];
        _first = new PostgreSqlBuilder(ContainerImages.Postgres).WithDatabase("watchpoint").WithNetwork(_network).WithNetworkAliases("first").WithCommand(settings).Build();
        _second = new ContainerBuilder(ContainerImages.Postgres)
            .WithNetwork(_network)
            .WithPortBinding(5432, assignRandomHostPort: true)
            .WithEnvironment("PGPASSWORD", PostgreSqlBuilder.DefaultPassword)
            .WithEnvironment("PGDATA", "/tmp/second")
            .WithCreateParameterModifier(p => p.User = "postgres")
            .WithEntrypoint("sh", "-c", $"pg_basebackup -h first -U {PostgreSqlBuilder.DefaultUsername} -D /tmp/second -R -X stream -c fast && chmod 700 /tmp/second && exec postgres {string.Join(' ', settings)}")
            .Build();
    }

    public string First => _first.GetConnectionString();

    public string Second => new NpgsqlConnectionStringBuilder(First) { Host = _second.Hostname, Port = _second.GetMappedPublicPort(5432) }.ConnectionString;

    public static async Task<TwoServers> StartAsync(CancellationToken ct)
    {
        var servers = new TwoServers();
        try
        {
            await servers._first.StartAsync(ct);
            await servers._first.ExecAsync(["sh", "-c", "echo 'host replication all all scram-sha-256' >> \"$PGDATA/pg_hba.conf\""], ct);
            await SqlAsync(servers.First, "SELECT pg_reload_conf()", ct);
            await servers._second.StartAsync(ct);
            await Eventually.UntilAsync(async () => await SqlAsync(servers.First, "SELECT count(*) FROM pg_stat_replication WHERE application_name = 'walreceiver' AND state = 'streaming'", ct) is 1L, because: "the second server follows", ct: ct, timeout: TimeSpan.FromSeconds(30));

            // Only the first one: the second would wait for nobody after its promotion.
            await SqlAsync(servers.First, "ALTER SYSTEM SET synchronous_standby_names = '*'", ct);
            await SqlAsync(servers.First, "SELECT pg_reload_conf()", ct);
            return servers;
        }
        catch
        {
            await servers.DisposeAsync();
            throw;
        }
    }

    /// <summary>A node that knows both, in this order.</summary>
    public StorageNode Node(bool secondFirst = false)
    {
        var (one, other) = secondFirst ? (Second, First) : (First, Second);
        var additional = new NpgsqlConnectionStringBuilder(other);
        return new StorageNode(one, ("Database:Databases:default:AdditionalHosts:0", $"{additional.Host}:{additional.Port}"));
    }

    /// <summary>The machine of the first one sleeps: its connections stay open and nothing answers.</summary>
    public Task FreezeFirstAsync(CancellationToken ct) => _first.PauseAsync(ct);

    public Task WakeFirstAsync(CancellationToken ct) => _first.UnpauseAsync(ct);

    public Task PromoteSecondAsync(CancellationToken ct) => SqlAsync(Second, "SELECT pg_promote()", ct);

    public static async Task<object?> SqlAsync(string server, string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(server + ";Pooling=false");
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _second.DisposeAsync();
        await _first.DisposeAsync();
        await _network.DisposeAsync();
    }
}
