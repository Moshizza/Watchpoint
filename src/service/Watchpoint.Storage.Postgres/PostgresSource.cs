using Npgsql;

namespace Watchpoint.Storage.Postgres;

/// <summary>
/// Where the connections to a database come from. With one server this is the data source of the driver and nothing else; with several, <see cref="PostgresServers"/>
/// chooses the server (spec STO §7.8). Every connection is watched for writes that nobody confirmed (§7.7).
/// </summary>
internal sealed class PostgresSource : IAsyncDisposable
{
    private readonly NpgsqlDataSource? _single;
    private readonly PostgresServers? _servers;

    public PostgresSource(NpgsqlDataSource single)
    {
        _single = single;
        Model = single;
        Confirmation = new PostgresConfirmation(hasSecond: false);
    }

    public PostgresSource(PostgresServers servers, NpgsqlDataSource model)
    {
        _servers = servers;
        Model = model;
        Confirmation = new PostgresConfirmation(hasSecond: true);
    }

    /// <summary>What EF Core learns the types of the database from. With several servers it opens none of its connections.</summary>
    public NpgsqlDataSource Model { get; }

    /// <summary>What the database owes.</summary>
    public PostgresConfirmation Confirmation { get; }

    /// <summary>Whether there are several servers.</summary>
    public bool HasSeveral => _servers is not null;

    /// <summary>A connection that is not open yet.</summary>
    public NpgsqlConnection CreateConnection() => _servers?.CreateConnection() ?? _single!.CreateConnection();

    /// <summary>Whether a connection that is not open yet is to the server that is used now. Waits a little when there is none.</summary>
    public ValueTask<bool> IsNewestAsync(NpgsqlConnection connection, CancellationToken ct) => _servers?.IsNewestAsync(connection, ct) ?? ValueTask.FromResult(true);

    /// <summary>Opens a connection whose writes are watched.</summary>
    public async ValueTask<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        if (_servers is not null)
        {
            return await _servers.OpenAsync(c => PostgresWrites.Watch(c, Confirmation), ct).ConfigureAwait(false);
        }

        var connection = _single!.CreateConnection();
        PostgresWrites.Watch(connection, Confirmation);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_servers is not null)
        {
            await _servers.DisposeAsync().ConfigureAwait(false);
        }

        await Model.DisposeAsync().ConfigureAwait(false);
    }
}
