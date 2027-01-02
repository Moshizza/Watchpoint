using System.Data.Common;

namespace Watchpoint.Storage.Contracts;

/// <summary>
/// The database went away while it was asked (spec STO §7.5): the one place that knows how that looks. When it happened at a commit, nobody knows whether the
/// transaction is written, and from outside nobody sees where it happened. So what was asked may be done, and is not simply asked again.
/// </summary>
public static class LostConnection
{
    /// <summary>Whether the connection to the database was lost, or the database stopped or did not answer in time.</summary>
    /// <param name="exception">What the database access threw.</param>
    /// <returns>Whether it may have written what it was asked to.</returns>
    public static bool Is(Exception? exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            // With any other code the database itself says that it ended the transaction.
            if (ex is DbException { IsTransient: true } db
                && (db.SqlState is not { } state || state.StartsWith("08", StringComparison.Ordinal) || state.StartsWith("57P", StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }
}
