using System.Data.Common;
using System.Runtime.CompilerServices;

namespace Watchpoint.Storage.Contracts;

/// <summary>
/// A write whose commit nobody confirmed (spec STO §7.7): it stands on one database server, but the wait for the second one was given up. When the first one is
/// lost now, the write is gone. So it is no success, and no failure either: it must not be told as done, and not simply be done again.
/// </summary>
public sealed class UnconfirmedWriteException : DbException
{
    private const string Text = "The write is on one database server only: the wait for the second one ended before it answered. It may be lost, and it may stay.";

    /// <summary>Initializes a new instance of the <see cref="UnconfirmedWriteException"/> class.</summary>
    public UnconfirmedWriteException()
        : base(Text)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="UnconfirmedWriteException"/> class.</summary>
    /// <param name="message">The message.</param>
    public UnconfirmedWriteException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="UnconfirmedWriteException"/> class.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public UnconfirmedWriteException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>It passes, as a lost connection does: every caller that knows one treats this like it.</summary>
    public override bool IsTransient => true;
}

/// <summary>The one place that knows whether the last write of a connection was confirmed (spec STO §7.7).</summary>
public static class UnconfirmedWrite
{
    private static readonly ConditionalWeakTable<DbConnection, Mark> _marks = [];

    /// <summary>Whether a write failed because nobody confirmed it.</summary>
    /// <param name="exception">What the database access threw.</param>
    /// <returns>Whether it is an unconfirmed write.</returns>
    public static bool Is(Exception? exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (ex is UnconfirmedWriteException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>For a provider: the server said on this connection that it gave up the wait.</summary>
    /// <param name="connection">The connection.</param>
    public static void Note(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        _marks.GetOrCreateValue(connection).Set = true;
    }

    /// <summary>Asked after each write: throws when nobody confirmed it.</summary>
    /// <param name="connection">The connection of the write.</param>
    /// <exception cref="UnconfirmedWriteException">The write is on one server only.</exception>
    public static void ThrowIfNoted(DbConnection? connection)
    {
        if (connection is not null && _marks.TryGetValue(connection, out var mark) && mark.Set)
        {
            mark.Set = false;
            throw new UnconfirmedWriteException();
        }
    }

    /// <summary>
    /// Commits. A <c>CommitAsync</c> of the driver alone is refused in <c>src/service</c> (WP0008), because it reports a write as done that nobody confirmed. The transactions of EF Core need it not:
    /// the provider asks there.
    /// </summary>
    /// <param name="transaction">The transaction.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>When it is committed and confirmed.</returns>
    /// <exception cref="UnconfirmedWriteException">The write is on one server only.</exception>
    public static async Task CommitConfirmedAsync(this DbTransaction transaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        var connection = transaction.Connection;
#pragma warning disable WP0008 // The one place that asks afterwards.
        await transaction.CommitAsync(ct).ConfigureAwait(false);
#pragma warning restore WP0008
        ThrowIfNoted(connection);
    }

    private sealed class Mark
    {
        public volatile bool Set;
    }
}
