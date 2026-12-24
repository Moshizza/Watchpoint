using Npgsql;

namespace Watchpoint.IntegrationTests.History;

/// <summary>Drops a database a test created itself: one without TimescaleDB.</summary>
internal sealed class DropDatabase(string adminConnectionString, string name, string connectionString) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        await using (var pooled = new NpgsqlConnection(connectionString))
        {
            NpgsqlConnection.ClearPool(pooled);
        }

        await using var admin = new NpgsqlConnection(adminConnectionString);
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", admin);
        await drop.ExecuteNonQueryAsync();
    }
}
