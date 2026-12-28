using System.Text.RegularExpressions;
using Npgsql;

namespace Watchpoint.Storage.Postgres;

/// <summary>Whether the database has what a script would make, for a program that is older than its database and must not run the script (spec STO §6.3).</summary>
internal static partial class PostgresTables
{
    /// <summary>The tables that a script makes.</summary>
    public static IReadOnlyList<string> Of(string script) => [.. CreateTable().Matches(script).Select(m => m.Groups[1].Value)];

    /// <summary>The names among <paramref name="tables"/> (tables or views) and <paramref name="schemas"/> that the database does not have.</summary>
    public static async Task<IReadOnlyList<string>> MissingAsync(NpgsqlConnection connection, IReadOnlyCollection<string> tables, IReadOnlyCollection<string> schemas, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT t FROM unnest(@tables) t WHERE to_regclass(t) IS NULL
            UNION ALL SELECT s FROM unnest(@schemas) s WHERE to_regnamespace(s) IS NULL
            """, connection);
        command.Parameters.AddWithValue("tables", tables.ToArray());
        command.Parameters.AddWithValue("schemas", schemas.ToArray());
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var missing = new List<string>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            missing.Add(reader.GetString(0));
        }

        return missing;
    }

    /// <summary>For a store that is ready only when all of them are there.</summary>
    /// <exception cref="InvalidOperationException">The newer version has not made one of them yet; the caller tries again.</exception>
    public static async Task RequireAsync(NpgsqlConnection connection, IReadOnlyCollection<string> tables, CancellationToken ct)
    {
        if (await MissingAsync(connection, tables, [], ct).ConfigureAwait(false) is { Count: > 0 } missing)
        {
            throw new InvalidOperationException($"The newer version of the database has not made {string.Join(", ", missing)} yet.");
        }
    }

    [GeneratedRegex(@"^\s*CREATE TABLE IF NOT EXISTS ([a-z_]+\.[a-z_0-9]+)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex CreateTable();
}
