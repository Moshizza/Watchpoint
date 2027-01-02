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

/// <summary>
/// What one database still owes: after an unconfirmed write, everybody who reads finds it, but the second server need not have it. Who tries again, finds it
/// "already there" and tells it as done would be wrong. So the next commit, and who looks whether a write is there, has the second server confirm all that was before.
/// </summary>
public abstract class WriteConfirmation
{
    private long _owed;
    private long _paid;

    /// <summary>Whether there is a second server: then a commit that failed may also be on one of them only.</summary>
    public abstract bool HasSecond { get; }

    internal bool Owes => Volatile.Read(ref _owed) > Volatile.Read(ref _paid);

    internal long Owed => Volatile.Read(ref _owed);

    internal void Owe() => Interlocked.Increment(ref _owed);

    internal void Paid(long owed)
    {
        for (var paid = Volatile.Read(ref _paid); paid < owed;)
        {
            var before = Interlocked.CompareExchange(ref _paid, owed, paid);
            if (before == paid)
            {
                return;
            }

            paid = before;
        }
    }

    /// <summary>Writes something small that changes nothing, so that the commit waits also when nothing else was written.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="transaction">Its transaction, or <see langword="null"/> for one of its own.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>When it is written.</returns>
    public abstract Task WriteMarkAsync(DbConnection connection, DbTransaction? transaction, CancellationToken ct);
}

/// <summary>The one place that knows whether the last write of a connection was confirmed (spec STO §7.7).</summary>
public static class UnconfirmedWrite
{
    private static readonly ConditionalWeakTable<DbConnection, Mark> _marks = [];

    /// <summary>Whether a write failed because nobody confirmed it.</summary>
    /// <param name="exception">What the database access threw.</param>
    /// <returns>Whether it is an unconfirmed write.</returns>
    public static bool Is(Exception? exception) => Find(exception) is not null;

    /// <summary>The unconfirmed write among the causes of a failure.</summary>
    /// <param name="exception">What the database access threw.</param>
    /// <returns>It, or <see langword="null"/>.</returns>
    public static UnconfirmedWriteException? Find(Exception? exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (ex is UnconfirmedWriteException found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>For a provider: the writes of this connection are watched.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="confirmation">What its database owes.</param>
    public static void Watch(DbConnection connection, WriteConfirmation confirmation)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(confirmation);
        _marks.AddOrUpdate(connection, new Mark(confirmation));
    }

    /// <summary>For a provider: the server said on this connection that it gave up the wait.</summary>
    /// <param name="connection">The connection.</param>
    public static void Note(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (_marks.TryGetValue(connection, out var mark))
        {
            mark.Confirmation.Owe();
            mark.Set = true;
        }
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

    /// <summary>For a provider, before a commit: when something is owed, this commit waits for the second server even if it wrote nothing.</summary>
    /// <param name="transaction">The transaction.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>When the commit can be made.</returns>
    public static async Task CommittingAsync(DbTransaction transaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (transaction.Connection is not { } connection || !_marks.TryGetValue(connection, out var mark) || !mark.Confirmation.Owes)
        {
            return;
        }

        var owed = mark.Confirmation.Owed;
        await mark.Confirmation.WriteMarkAsync(connection, transaction, ct).ConfigureAwait(false);
        mark.Paying = owed;
    }

    /// <summary>For a provider, after a commit that was answered.</summary>
    /// <param name="connection">The connection.</param>
    /// <exception cref="UnconfirmedWriteException">The write is on one server only.</exception>
    public static void Committed(DbConnection? connection)
    {
        ThrowIfNoted(connection);
        if (connection is not null && _marks.TryGetValue(connection, out var mark) && mark.Paying > 0)
        {
            mark.Confirmation.Paid(mark.Paying);
            mark.Paying = 0;
        }
    }

    /// <summary>For a provider, after a write that failed or was given up: nobody knows whether it is there.</summary>
    /// <param name="connection">The connection.</param>
    /// <exception cref="UnconfirmedWriteException">The write is on one server only, whatever else was the matter.</exception>
    public static void Failed(DbConnection? connection)
    {
        ThrowIfNoted(connection);
        if (connection is not null && _marks.TryGetValue(connection, out var mark) && mark.Confirmation.HasSecond)
        {
            mark.Paying = 0;
            mark.Confirmation.Owe();
        }
    }

    /// <summary>
    /// For those who look whether a write of before is there and go on as if it was done: after an unconfirmed one, the second server must have it first.
    /// Costs nothing when none is owed. Not inside a transaction: its commit does it.
    /// </summary>
    /// <param name="connection">An open connection without a transaction.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>When all that was written before is confirmed.</returns>
    /// <exception cref="UnconfirmedWriteException">It is still on one server only.</exception>
    public static async Task ConfirmEarlierAsync(DbConnection connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (_marks.TryGetValue(connection, out var mark) && mark.Confirmation.Owes)
        {
            var owed = mark.Confirmation.Owed;
            await mark.Confirmation.WriteMarkAsync(connection, null, ct).ConfigureAwait(false);
            ThrowIfNoted(connection);
            mark.Confirmation.Paid(owed);
        }
    }

    /// <summary>
    /// Commits. A <c>CommitAsync</c> of the driver alone is refused in <c>src/service</c> (WP0008), because it reports a write as done that nobody confirmed.
    /// The transactions of EF Core do not need this: the provider asks there.
    /// </summary>
    /// <param name="transaction">The transaction.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>When it is committed and confirmed.</returns>
    /// <exception cref="UnconfirmedWriteException">The write is on one server only.</exception>
    public static async Task CommitConfirmedAsync(this DbTransaction transaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        var connection = transaction.Connection;
        await CommittingAsync(transaction, ct).ConfigureAwait(false);
        try
        {
#pragma warning disable WP0008 // The one place that asks afterwards.
            await transaction.CommitAsync(ct).ConfigureAwait(false);
#pragma warning restore WP0008
        }
        catch
        {
            Failed(connection);
            throw;
        }

        Committed(connection);
    }

    private sealed class Mark(WriteConfirmation confirmation)
    {
        public volatile bool Set;

        public WriteConfirmation Confirmation { get; } = confirmation;

        /// <summary>What the commit that is under way confirms.</summary>
        public long Paying { get; set; }
    }
}
