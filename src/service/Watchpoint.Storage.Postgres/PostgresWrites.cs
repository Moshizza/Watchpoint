using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Storage.Postgres;

/// <summary>
/// Notices the one sentence with which PostgreSQL gives up waiting for the second server (spec STO §7.7): the commit is done on this server, the answer is a
/// success, and only a warning beside it says that nobody else has the write. It comes after the command timeout, a cancelled token and a cancel from outside.
/// </summary>
internal static class PostgresWrites
{
    /// <summary>The function of the server that writes the warning. Its text is in the language of the server.</summary>
    private const string Waiting = "SyncRepWaitForLSN";

    private static readonly NoticeEventHandler _listen = static (sender, e) =>
    {
        if (e.Notice.Routine == Waiting && sender is NpgsqlConnection connection)
        {
            UnconfirmedWrite.Note(connection);
        }
    };

    /// <summary>Opens a connection whose writes are watched.</summary>
    public static async ValueTask<NpgsqlConnection> OpenAsync(this NpgsqlDataSource source, CancellationToken ct)
    {
        var connection = source.CreateConnection();
        Watch(connection);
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

    /// <summary>Runs a command that may be a transaction of its own.</summary>
    /// <exception cref="UnconfirmedWriteException">The write is on one server only.</exception>
    public static async Task<int> ExecuteConfirmedAsync(this NpgsqlCommand command, CancellationToken ct)
    {
#pragma warning disable WP0008 // The one place that asks afterwards.
        var rows = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
#pragma warning restore WP0008
        UnconfirmedWrite.ThrowIfNoted(command.Connection);
        return rows;
    }

    /// <summary>Listens on a connection, once.</summary>
    public static void Watch(NpgsqlConnection connection)
    {
        connection.Notice -= _listen;
        connection.Notice += _listen;
    }
}

/// <summary>The same for everything that goes through EF Core: each transaction, and each command that is one of its own.</summary>
internal sealed class ConfirmedWrites : IDbConnectionInterceptor, IDbTransactionInterceptor, IDbCommandInterceptor
{
    public static ConfirmedWrites Instance { get; } = new();

    public DbConnection ConnectionCreated(ConnectionCreatedEventData eventData, DbConnection result)
    {
        if (result is NpgsqlConnection connection)
        {
            PostgresWrites.Watch(connection);
        }

        return result;
    }

    public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        UnconfirmedWrite.ThrowIfNoted(eventData.Context?.Database.GetDbConnection());
        return Task.CompletedTask;
    }

    public ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        UnconfirmedWrite.ThrowIfNoted(eventData.Connection);
        return ValueTask.FromResult(result);
    }

    public ValueTask<object?> ScalarExecutedAsync(DbCommand command, CommandExecutedEventData eventData, object? result, CancellationToken cancellationToken = default)
    {
        UnconfirmedWrite.ThrowIfNoted(eventData.Connection);
        return ValueTask.FromResult(result);
    }

    /// <summary>SaveChanges of one row reads its answer: the warning is there when the reader is at its end.</summary>
    public InterceptionResult DataReaderDisposing(DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
    {
        UnconfirmedWrite.ThrowIfNoted(command.Connection);
        return result;
    }
}
