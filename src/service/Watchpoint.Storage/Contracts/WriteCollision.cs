using System.Data.Common;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Storage.Contracts;

/// <summary>
/// Two transactions that met in the database (spec STO §7.5): the one place that knows the codes. The database ended the whole transaction, so nothing of
/// it is written, and only the whole transaction can be done again, never the statement that failed.
/// </summary>
public static class WriteCollision
{
    private const string SerializationFailure = "40001";
    private const string DeadlockDetected = "40P01";
    private const string LockNotAvailable = "55P03";
    private const string BusyEnding = ".write.busy";

    /// <summary>Whether the database ended the transaction because of another one: they waited for each other, read what the other wrote, or a lock was held for too long.</summary>
    /// <param name="exception">What the database access threw.</param>
    /// <returns>Whether it was a collision.</returns>
    public static bool Is(Exception? exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (ex is DbException { SqlState: SerializationFailure or DeadlockDetected or LockNotAvailable })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether an answer is that of a collision: <c>storage.write.busy</c>, or the code a module has for it (<c>registry.write.busy</c>).</summary>
    /// <param name="error">The error.</param>
    /// <returns>Whether the same request can be sent again.</returns>
    public static bool IsAnswer(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return error.Code.Value.EndsWith(BusyEnding, StringComparison.Ordinal);
    }
}
