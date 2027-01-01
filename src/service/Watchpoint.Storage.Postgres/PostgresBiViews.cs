using Npgsql;

namespace Watchpoint.Storage.Postgres;

/// <summary>
/// The views of the BI tools hold on to the columns they read: PostgreSQL refuses to drop one or to change its type. An update goes first, so the views
/// go when they are in its way; the next round makes them again (spec RPT §7.1, STO §6.3).
/// </summary>
internal static class PostgresBiViews
{
    public const string Schema = "wp_bi";

    /// <summary>Runs a script of a store, once more without the views when they were in its way.</summary>
    public static async Task RunAsync(NpgsqlDataSource source, Func<Task> script, CancellationToken ct)
    {
        try
        {
            await script().ConfigureAwait(false);
        }
        catch (PostgresException ex) when (IsInTheWay(ex))
        {
            if (!await RemoveAsync(source, ex, ct).ConfigureAwait(false))
            {
                throw;
            }

            await script().ConfigureAwait(false);
        }
    }

    /// <summary>Removes the views when they can be the reason of a failure, and what somebody else has built on them.</summary>
    /// <returns>Whether there were any: then it is worth trying again.</returns>
    public static async Task<bool> RemoveAsync(NpgsqlDataSource source, Exception failure, CancellationToken ct)
    {
        var cause = failure;
        while (cause is not null and not PostgresException)
        {
            cause = cause.InnerException;
        }

        if (cause is not PostgresException postgres || !IsInTheWay(postgres))
        {
            return false;
        }

        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var find = new NpgsqlCommand($"SELECT string_agg(c.oid::regclass::text, ', ') FROM pg_class c WHERE c.relnamespace = to_regnamespace('{Schema}') AND c.relkind = 'v' AND c.relname ~ '^v[0-9]+_'", connection);
        if (await find.ExecuteScalarAsync(ct).ConfigureAwait(false) is not string views)
        {
            return false;
        }

        // The names come quoted from PostgreSQL.
#pragma warning disable CA2100
        await using var drop = new NpgsqlCommand($"DROP VIEW IF EXISTS {views} CASCADE", connection);
#pragma warning restore CA2100
        await drop.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>"Other objects depend on it", and "cannot alter type of a column used by a view".</summary>
    private static bool IsInTheWay(PostgresException exception) => exception.SqlState is PostgresErrorCodes.DependentObjectsStillExist or PostgresErrorCodes.FeatureNotSupported;
}
