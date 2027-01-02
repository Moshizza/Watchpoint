using DotNet.Testcontainers.Configurations;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Testcontainers.PostgreSql;
using Watchpoint.PushRelay.Storage;
using Xunit;

namespace Watchpoint.PushRelay.Tests;

/// <summary>One PostgreSQL 17 for the run, and a database of its own for every test, prepared by the relay's own <c>migrate</c>.</summary>
public sealed class RelayDatabase : IAsyncLifetime
{
    private const string Image = "postgres:17-alpine@sha256:84962f84a57fd2e6333de040999ad81cb6497e10bbf428579955fec06c5db325";
    private const string Login = "relay_app";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private PostgreSqlContainer? _server;
    private int _count;

    /// <summary>Creates a database and returns the connection strings of its owner and of the relay.</summary>
    internal async Task<(string Owner, string Relay)> CreateAsync(CancellationToken ct)
    {
        // The rule of the product's tests (TST §5.4): without Docker skipped on a developer's machine, red in CI.
        if (TestcontainersSettings.OS.DockerEndpointAuthConfig is null)
        {
            Assert.SkipUnless(Environment.GetEnvironmentVariable("WATCHPOINT_REQUIRE_CONTAINERS") == "1", "Docker not available");
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (_server is null)
            {
                var server = new PostgreSqlBuilder(Image).Build();
                await server.StartAsync(ct);
                _server = server;
                await ExecuteAsync($"CREATE ROLE {Login} LOGIN PASSWORD 'relay-tests'; CREATE DATABASE prepared", ct);
                var (owner, relay) = Strings("prepared");
                await DatabaseSetup.RunAsync(Settings(owner, relay), ct);
                NpgsqlConnection.ClearAllPools();
            }

            var name = $"relay_{++_count}";
            await ExecuteAsync($"CREATE DATABASE {name} TEMPLATE prepared", ct);
            return Strings(name);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>An empty database on the same server, for a node of the product.</summary>
    internal async Task<string> EmptyAsync(CancellationToken ct)
    {
        await CreateAsync(ct); // Starts the server.
        var name = $"node_{Interlocked.Increment(ref _count)}";
        await ExecuteAsync($"CREATE DATABASE {name}", ct);
        return Strings(name).Owner;
    }

    /// <summary>Takes a database away from those who use it.</summary>
    internal async Task DropAsync(string connection, CancellationToken ct) =>
        await ExecuteAsync($"DROP DATABASE {new NpgsqlConnectionStringBuilder(connection).Database} WITH (FORCE)", ct);

    internal static IConfiguration Settings(string owner, string relay) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["ConnectionStrings:PushRelayOwner"] = owner,
        ["ConnectionStrings:PushRelay"] = relay,
    }).Build();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        _gate.Dispose();
    }

    private (string Owner, string Relay) Strings(string database)
    {
        var owner = new NpgsqlConnectionStringBuilder(_server!.GetConnectionString()) { Database = database, MaxPoolSize = 10 };
        return (owner.ConnectionString, new NpgsqlConnectionStringBuilder(owner.ConnectionString) { Username = Login, Password = "relay-tests" }.ConnectionString);
    }

    private async Task ExecuteAsync(string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(_server!.GetConnectionString());
        await connection.OpenAsync(ct);
        foreach (var statement in sql.Split(';'))
        {
            await using var command = new NpgsqlCommand(statement, connection);
            await command.ExecuteNonQueryAsync(ct);
        }
    }
}
