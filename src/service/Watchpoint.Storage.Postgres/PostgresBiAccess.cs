using System.Security.Cryptography;
using System.Text;
using Npgsql;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Storage.Postgres;

/// <summary>
/// The BI access of one PostgreSQL database (spec RPT §7.1). The role gets each view by name and never "all tables" or a default privilege: what a later
/// migration adds is not readable. The views run with the rights of their owner, the user of the node.
/// </summary>
internal sealed class PostgresBiAccess(NpgsqlDataSource source, DatabaseGate gate, IReadOnlyCollection<StoreKind> stores) : IBiAccess
{
    public const string Role = "watchpoint_bi";
    public const string Schema = PostgresBiViews.Schema;

    /// <summary>Defaults of a session of the role. Whoever is signed in can change them, except the number of connections.</summary>
    private const string RoleSettings = $"""
        ALTER ROLE {Role} SET statement_timeout = '60s';
        ALTER ROLE {Role} SET idle_in_transaction_session_timeout = '10min';
        ALTER ROLE {Role} SET default_transaction_read_only = on;
        """;

    /// <summary>By hand, a new role or one that was switched off or renewed: psql sends the verifier of what is typed.</summary>
    private const string SignIn = $"""
        \password {Role}
        ALTER ROLE {Role} LOGIN;
        """;

    private const string CreateRole = $"CREATE ROLE {Role} NOLOGIN NOINHERIT CONNECTION LIMIT 10;";

    private const string WritingFunctions = """
        (p.pronamespace = 'pg_catalog'::regnamespace AND p.proname IN ('lo_creat', 'lo_create', 'lo_from_bytea')
             OR p.proname = 'add_job' AND EXISTS (SELECT 1 FROM pg_depend d JOIN pg_extension e ON e.oid = d.refobjid
                                                  WHERE d.objid = p.oid AND d.deptype = 'e' AND e.extname = 'timescaledb'))
        """;

    /// <summary>
    /// Functions with which PostgreSQL and TimescaleDB let everybody write in every database: they make large objects and jobs in the background. The
    /// node uses none of them. Only a superuser can take them away.
    /// </summary>
    private const string RevokeFunctions = $"""
        DO $$ DECLARE f regprocedure; BEGIN
          FOR f IN SELECT p.oid FROM pg_proc p WHERE {WritingFunctions}
          LOOP EXECUTE 'REVOKE EXECUTE ON FUNCTION ' || f || ' FROM PUBLIC'; END LOOP;
        END $$;
        """;

    /// <summary>The parts of a store: its script, its views and a table that is there when all are (each store makes its tables in one transaction).</summary>
    private static readonly (StoreKind Store, string Script, string[] Views, string Table)[] _all =
    [
        (StoreKind.Configuration, "bi-configuration.sql", ["v1_devices", "v1_locations"], "wp_registry.devices"),
        (StoreKind.History, "bi-history.sql", ["v1_alarms", "v1_alarm_timeline", "v1_events", "v1_commands"], "wp_history.commands"),
        (StoreKind.Audit, "bi-audit.sql", ["v1_audit"], "wp_audit.records"),
    ];

    private readonly (StoreKind Store, string Script, string[] Views, string Table)[] _parts = [.. _all.Where(p => stores.Contains(p.Store))];

    private string[] Views => [.. _parts.SelectMany(p => p.Views).Select(v => $"{Schema}.{v}")];

    /// <summary>The script of a store, with the names of the fields that refer to a person.</summary>
    internal static string Script(string name) => PostgresProvider.EmbeddedSql(name)
        .Replace("/*REFERENCES*/", $"ARRAY[{string.Join(", ", HistoryPersonReferences.Fields.Select(f => $"'{f}'"))}]", StringComparison.Ordinal);

    /// <summary>Stands as the comment of the schema when the views are those of this program.</summary>
    private string Mark => "Watchpoint " + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(_parts.Select(p => Script(p.Script))))));

    public async Task<bool> InstallAsync(CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await LockAsync(connection, ct).ConfigureAwait(false);
        var views = await InstallAsync(connection, transaction, ct).ConfigureAwait(false);
        if (views == ViewsState.Missing)
        {
            return false;
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return views == ViewsState.Ready;
    }

    public async Task<BiAccessState> StateAsync(CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        return await StateAsync(connection, ct).ConfigureAwait(false);
    }

    public async Task<BiAccessOutcome> EnableAsync(string password, string? seen, string version, CancellationToken ct)
    {
        var verifier = ScramVerifier.Of(password);
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using (var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            await LockAsync(connection, ct).ConfigureAwait(false);
            var state = await StateAsync(connection, ct).ConfigureAwait(false);
            if (Refusal(state) is { } refused)
            {
                return refused;
            }

            if (state.Version != seen)
            {
                return BiAccessOutcome.Changed;
            }

            if (!state.RoleExists)
            {
                // As a member the node may end the connections of the role; it gets no right by it that it does not have.
                await ExecuteAsync(connection, CreateRole, ct).ConfigureAwait(false);
                await ExecuteAsync(connection, $"GRANT {Role} TO CURRENT_USER WITH INHERIT TRUE", ct).ConfigureAwait(false);
            }

            // Views that are read at this moment stay as they are: a password does not wait for a backup.
            if (await InstallAsync(connection, transaction, ct).ConfigureAwait(false) == ViewsState.Missing)
            {
                return BiAccessOutcome.NotReady;
            }

            await ExecuteAsync(connection, RoleSettings, ct).ConfigureAwait(false);
            await ExecuteAsync(connection, $"ALTER ROLE {Role} WITH LOGIN CONNECTION LIMIT 10 PASSWORD '{verifier}'", ct).ConfigureAwait(false);
            await StampAsync(connection, version, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        await EndConnectionsAsync(connection, ct).ConfigureAwait(false);
        return BiAccessOutcome.Done;
    }

    public async Task<BiAccessOutcome> DisableAsync(string version, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using (var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            await LockAsync(connection, ct).ConfigureAwait(false);
            var state = await StateAsync(connection, ct).ConfigureAwait(false);
            if (!state.RoleExists)
            {
                return BiAccessOutcome.Done;
            }

            // Also a role that can do too much is switched off.
            if (!state.CanManage)
            {
                return BiAccessOutcome.NotAllowed;
            }

            await ExecuteAsync(connection, $"ALTER ROLE {Role} WITH NOLOGIN PASSWORD NULL", ct).ConfigureAwait(false);
            await StampAsync(connection, version, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        await EndConnectionsAsync(connection, ct).ConfigureAwait(false);
        return BiAccessOutcome.Done;
    }

    private enum ViewsState
    {
        /// <summary>A store has not made its tables yet, or the views cannot be made now.</summary>
        Missing,

        /// <summary>They are there, but of another version; somebody reads them.</summary>
        Busy,

        Ready,
    }

    private static BiAccessOutcome? Refusal(BiAccessState state) =>
        state.Unsafe ? BiAccessOutcome.RoleUnsafe : !state.CanManage ? BiAccessOutcome.NotAllowed : null;

    private static Task LockAsync(NpgsqlConnection connection, CancellationToken ct) =>
        ExecuteAsync(connection, "SET LOCAL lock_timeout = '5s'; SELECT pg_advisory_xact_lock(hashtext('wp_bi'))", ct);

    /// <summary>The views and the rights on them. An older program than the database leaves the views as the newer one made them (spec STO §6.3).</summary>
    /// <remarks>
    /// Making a view needs it alone: behind the lock that waits for a reader or a backup every new reader waits too. So views that are as this program makes them
    /// are not touched, and busy ones are left for the next round.
    /// </remarks>
    private async Task<ViewsState> InstallAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        var busy = false;
        if (await gate.IsNewerAsync(ct).ConfigureAwait(false))
        {
            if (await PostgresTables.MissingAsync(connection, Views, [], ct).ConfigureAwait(false) is { Count: > 0 })
            {
                return ViewsState.Missing;
            }
        }
        else
        {
            if (await PostgresTables.MissingAsync(connection, [.. _parts.Select(p => p.Table)], [], ct).ConfigureAwait(false) is { Count: > 0 })
            {
                return ViewsState.Missing;
            }

            var missing = await PostgresTables.MissingAsync(connection, Views, [], ct).ConfigureAwait(false) is { Count: > 0 };
            if (missing || await MarkAsync(connection, ct).ConfigureAwait(false) != Mark)
            {
                await transaction.SaveAsync("views", ct).ConfigureAwait(false);
                try
                {
                    await ExecuteAsync(connection, $"SET LOCAL lock_timeout = '1s'; CREATE SCHEMA IF NOT EXISTS {Schema}", ct).ConfigureAwait(false);
                    foreach (var part in _parts)
                    {
                        await ExecuteAsync(connection, Script(part.Script), ct).ConfigureAwait(false);
                    }

                    await ExecuteAsync(connection, $"COMMENT ON SCHEMA {Schema} IS '{Mark}'; SET LOCAL lock_timeout = '5s'", ct).ConfigureAwait(false);
                }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
                {
                    await transaction.RollbackAsync("views", ct).ConfigureAwait(false);
                    if (missing)
                    {
                        return ViewsState.Missing;
                    }

                    busy = true;
                }
            }
        }

        // A role that can do more than it should gets nothing from us.
        if (await StateAsync(connection, ct).ConfigureAwait(false) is { RoleExists: true, Unsafe: false })
        {
            await ExecuteAsync(connection, $"GRANT USAGE ON SCHEMA {Schema} TO {Role}; GRANT SELECT ON {string.Join(", ", Views)} TO {Role}", ct).ConfigureAwait(false);
            await CloseWaysToWriteAsync(connection, ct).ConfigureAwait(false);
        }

        return busy ? ViewsState.Busy : ViewsState.Ready;
    }

    private static async Task<string?> MarkAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"SELECT obj_description(to_regnamespace('{Schema}'), 'pg_namespace')", connection);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    /// <summary>Who changes the access later has to have seen this change.</summary>
    private static Task StampAsync(NpgsqlConnection connection, string version, CancellationToken ct) =>
        ExecuteAsync(connection, $"COMMENT ON ROLE {Role} IS '{version.Replace("'", "''", StringComparison.Ordinal)}'", ct);

    private async Task<BiAccessState> StateAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        var ready = await PostgresTables.MissingAsync(connection, Views, [], ct).ConfigureAwait(false) is { Count: 0 };
        await using var command = new NpgsqlCommand($"""
            SELECT r.oid IS NOT NULL,
                   coalesce(r.rolcanlogin, false),
                   coalesce(r.rolsuper OR r.rolcreaterole OR r.rolcreatedb OR r.rolreplication OR r.rolbypassrls
                     OR EXISTS (SELECT 1 FROM pg_auth_members m WHERE m.member = r.oid)
                     OR EXISTS (SELECT 1 FROM pg_shdepend d WHERE d.refclassid = 'pg_authid'::regclass AND d.refobjid = r.oid
                                AND (d.deptype = 'o'
                                  -- A right that names the role, on anything: a table, a column, a schema, a function, a type, what is made later…
                                  OR d.deptype = 'a' AND d.dbid IN (0, (SELECT oid FROM pg_database WHERE datname = current_database()))
                                    AND NOT (d.classid = 'pg_database'::regclass
                                      OR d.classid = 'pg_namespace'::regclass AND d.objid = to_regnamespace('{Schema}')::oid
                                      OR d.classid = 'pg_class'::regclass AND EXISTS (SELECT 1 FROM pg_class c WHERE c.oid = d.objid AND c.relnamespace = to_regnamespace('{Schema}')::oid))))
                     -- What is left may be given by name, but only to sign in, to look into the schema and to read.
                     OR EXISTS (SELECT 1 FROM pg_database b, aclexplode(b.datacl) a WHERE a.grantee = r.oid AND a.privilege_type <> 'CONNECT')
                     OR EXISTS (SELECT 1 FROM pg_namespace n, aclexplode(n.nspacl) a WHERE a.grantee = r.oid AND a.privilege_type <> 'USAGE')
                     OR EXISTS (SELECT 1 FROM pg_class c, aclexplode(c.relacl) a WHERE a.grantee = r.oid AND a.privilege_type <> 'SELECT')
                     OR EXISTS (SELECT 1 FROM pg_attribute t, aclexplode(t.attacl) a WHERE a.grantee = r.oid AND a.privilege_type <> 'SELECT'), false),
                   me.rolsuper OR (me.rolcreaterole AND (r.oid IS NULL OR pg_has_role(me.oid, r.oid, 'MEMBER WITH ADMIN OPTION'))),
                   (SELECT count(*) FROM pg_stat_activity s WHERE s.usesysid = r.oid),
                   current_database()::text, current_user::text,
                   shobj_description(r.oid, 'pg_authid'),
                   coalesce(has_database_privilege(r.oid, current_database(), 'TEMPORARY'), false),
                   coalesce(has_schema_privilege(r.oid, to_regnamespace('public')::oid, 'CREATE'), false),
                   coalesce((SELECT bool_or(has_function_privilege(r.oid, p.oid, 'EXECUTE')) FROM pg_proc p WHERE {WritingFunctions}), false)
            FROM pg_roles me LEFT JOIN pg_roles r ON r.rolname = '{Role}'
            WHERE me.rolname = current_user
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        var canManage = reader.GetBoolean(3);
        var (database, user) = (reader.GetString(5), reader.GetString(6));
        string[] open =
        [
            .. reader.GetBoolean(8) ? [RevokeTemporary(database, user)] : Array.Empty<string>(),
            .. reader.GetBoolean(9) ? [RevokePublic] : Array.Empty<string>(),
            .. reader.GetBoolean(10) ? [RevokeFunctions] : Array.Empty<string>(),
        ];
        return new BiAccessState(Role, ready, reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2), canManage, (int)reader.GetInt64(4),
            canManage ? null : Commands(database, user))
        {
            Version = await reader.IsDBNullAsync(7, ct).ConfigureAwait(false) ? null : reader.GetString(7),
            Close = open.Length == 0 || reader.GetBoolean(2) ? null : string.Join('\n', open).ReplaceLineEndings("\n"),
        };
    }

    private const string RevokePublic = "REVOKE CREATE ON SCHEMA public FROM PUBLIC;";

    /// <summary>The node makes temporary tables itself and keeps the right.</summary>
    private static string RevokeTemporary(string database, string user) => $"""
        GRANT TEMPORARY ON DATABASE {Quoted(database)} TO {Quoted(user)};
        REVOKE TEMPORARY ON DATABASE {Quoted(database)} FROM PUBLIC;
        """;

    /// <summary>For a node that may not make roles. psql asks for the password and sends its verifier only.</summary>
    private static BiAccessCommands Commands(string database, string user) => new(
        $"""
        {CreateRole}
        {RoleSettings}
        {RevokeTemporary(database, user)}
        {RevokePublic}
        {RevokeFunctions}
        {SignIn}
        """.ReplaceLineEndings("\n"),
        SignIn.ReplaceLineEndings("\n"),
        $"ALTER ROLE {Role} NOLOGIN PASSWORD NULL;");

    /// <summary>
    /// Takes from everybody what would let the role write although it has no right on a table: temporary tables, when the node owns the database (an
    /// owner keeps the right, whoever that is later); tables in the schema <c>public</c>, which databases from before PostgreSQL 15 allow; and the
    /// functions of <see cref="RevokeFunctions"/>, when it is a superuser. An update of TimescaleDB may give them back, so this is done in every round.
    /// </summary>
    private static async Task CloseWaysToWriteAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT current_database()::text, d.datdba = me.oid, me.rolsuper,
                   EXISTS (SELECT 1 FROM pg_namespace n, aclexplode(n.nspacl) a
                           WHERE n.nspname = 'public' AND a.grantee = 0 AND a.privilege_type = 'CREATE' AND pg_has_role(me.oid, n.nspowner, 'USAGE'))
            FROM pg_database d, pg_roles me WHERE d.datname = current_database() AND me.rolname = current_user
            """, connection);
        string database;
        bool owner, super, open;
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            await reader.ReadAsync(ct).ConfigureAwait(false);
            (database, owner, super, open) = (reader.GetString(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3));
        }

        if (owner)
        {
            await ExecuteAsync(connection, $"REVOKE TEMPORARY ON DATABASE {Quoted(database)} FROM PUBLIC", ct).ConfigureAwait(false);
        }

        if (open)
        {
            await ExecuteAsync(connection, RevokePublic, ct).ConfigureAwait(false);
        }

        if (super)
        {
            await ExecuteAsync(connection, RevokeFunctions, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Of every database of the server. What the node may not end stays, and is counted in the state.</summary>
    private static async Task EndConnectionsAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        try
        {
            await ExecuteAsync(connection, $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE usename = '{Role}'", ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
        }
    }

    private static string Quoted(string name) => $"\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
