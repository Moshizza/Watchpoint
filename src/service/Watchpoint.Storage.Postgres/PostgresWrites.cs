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

    /// <summary>Runs a command that may be a transaction of its own.</summary>
    /// <exception cref="UnconfirmedWriteException">The write is on one server only.</exception>
    public static async Task<int> ExecuteConfirmedAsync(this NpgsqlCommand command, CancellationToken ct)
    {
        var connection = command.Connection ?? throw new InvalidOperationException("A command that writes needs a connection of OpenAsync: one of the data source itself is not watched.");
        try
        {
#pragma warning disable WP0008 // The one place that asks afterwards.
            var rows = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
#pragma warning restore WP0008
            UnconfirmedWrite.ThrowIfNoted(connection);
            return rows;
        }
        catch (Exception ex) when (ex is not UnconfirmedWriteException)
        {
            UnconfirmedWrite.ThrowIfNoted(connection);
            throw;
        }
    }

    /// <summary>Listens on a connection, once.</summary>
    public static void Watch(NpgsqlConnection connection, PostgresConfirmation confirmation)
    {
        UnconfirmedWrite.Watch(connection, confirmation);
        connection.Notice -= _listen;
        connection.Notice += _listen;
    }
}

/// <summary>What a PostgreSQL database owes.</summary>
internal sealed class PostgresConfirmation(bool hasSecond) : WriteConfirmation
{
    public override bool HasSecond => hasSecond;

    /// <summary>A message in the log of the database that nobody reads. A commit that only took a transaction id would not wait.</summary>
    public override async Task WriteMarkAsync(DbConnection connection, DbTransaction? transaction, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT pg_logical_emit_message(true, 'watchpoint', '')";
        await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>The same for everything that goes through EF Core: each transaction, and each command that is one of its own.</summary>
internal sealed class ConfirmedWrites(PostgresSource source)
    : IDbConnectionInterceptor, IDbTransactionInterceptor, IDbCommandInterceptor, ISaveChangesInterceptor
{
    /// <summary>With several servers the source chooses the one; with one EF Core goes on as always.</summary>
    public InterceptionResult<DbConnection> ConnectionCreating(ConnectionCreatingEventData eventData, InterceptionResult<DbConnection> result) =>
        source.HasSeveral ? InterceptionResult<DbConnection>.SuppressWithResult(source.CreateConnection()) : result;

    /// <summary>A context made before a change of server, or before any server was known, gets a connection to the one of now.</summary>
    public async ValueTask<InterceptionResult> ConnectionOpeningAsync(
        DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (source.HasSeveral && connection is NpgsqlConnection own && !await source.IsNewestAsync(own, cancellationToken).ConfigureAwait(false))
        {
            var newest = source.CreateConnection();
            PostgresWrites.Watch(newest, source.Confirmation);
            eventData.Context!.Database.SetDbConnection(newest, contextOwnsConnection: true);
        }

        return result;
    }

    public DbConnection ConnectionCreated(ConnectionCreatedEventData eventData, DbConnection result)
    {
        if (result is NpgsqlConnection connection)
        {
            PostgresWrites.Watch(connection, source.Confirmation);
        }

        return result;
    }

    public async ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        await UnconfirmedWrite.CommittingAsync(transaction, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        UnconfirmedWrite.Committed(eventData.Context?.Database.GetDbConnection());
        return Task.CompletedTask;
    }

    public Task TransactionFailedAsync(DbTransaction transaction, TransactionErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        UnconfirmedWrite.Failed(eventData.Context?.Database.GetDbConnection());
        return Task.CompletedTask;
    }

    /// <summary>An update that found nothing to do writes nothing, and its commit does not wait.</summary>
    public async ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        UnconfirmedWrite.ThrowIfNoted(command.Connection);
        if (command.Transaction is null && command.Connection is { } connection)
        {
            await UnconfirmedWrite.ConfirmEarlierAsync(connection, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    public ValueTask<object?> ScalarExecutedAsync(DbCommand command, CommandExecutedEventData eventData, object? result, CancellationToken cancellationToken = default)
    {
        UnconfirmedWrite.ThrowIfNoted(command.Connection);
        return ValueTask.FromResult(result);
    }

    /// <summary>A command with an answer: the warning is there when the reader is at its end.</summary>
    public InterceptionResult DataReaderDisposing(DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
    {
        UnconfirmedWrite.ThrowIfNoted(command.Connection);
        return result;
    }

    public ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        UnconfirmedWrite.ThrowIfNoted(eventData.Context?.Database.GetDbConnection());
        return ValueTask.FromResult(result);
    }

    /// <summary>
    /// Out of the <see cref="DbUpdateException"/> that EF Core makes of it: most who catch that one take it as "another one stored the row first", look, find
    /// their own row and go on as if it was done.
    /// </summary>
    public async Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        if (UnconfirmedWrite.Find(eventData.Exception) is { } unconfirmed)
        {
            throw unconfirmed;
        }

        if (eventData.Context?.Database is not { } database)
        {
            return;
        }

        var connection = database.GetDbConnection();
        UnconfirmedWrite.ThrowIfNoted(connection);
        if (database.CurrentTransaction is null && eventData.Exception is DbUpdateException { InnerException: PostgresException })
        {
            // The row that was in the way may be the own one of the try before.
            await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await UnconfirmedWrite.ConfirmEarlierAsync(connection, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await database.CloseConnectionAsync().ConfigureAwait(false);
            }
        }
    }

    public Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        UnconfirmedWrite.ThrowIfNoted(eventData.Context?.Database.GetDbConnection());
        return Task.CompletedTask;
    }
}
