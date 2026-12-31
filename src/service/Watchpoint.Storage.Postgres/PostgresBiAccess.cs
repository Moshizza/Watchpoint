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
    public const string Schema = "wp_bi";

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

    /// <summary>
    /// Functions with which PostgreSQL and TimescaleDB let everybody write in every database: they make large objects and jobs in the background. The
    /// node uses none of them. Only a superuser can take them away.
    /// </summary>
    private const string RevokeFunctions = """
        DO $$ DECLARE f regprocedure; BEGIN
          FOR f IN SELECT p.oid FROM pg_proc p WHERE p.pronamespace = 'pg_catalog'::regnamespace AND p.proname IN ('lo_creat', 'lo_create', 'lo_from_bytea')
             OR p.proname = 'add_job' AND EXISTS (SELECT 1 FROM pg_depend d JOIN pg_extension e ON e.oid = d.refobjid
                                                  WHERE d.objid = p.oid AND d.deptype = 'e' AND e.extname = 'timescaledb')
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

    public async Task<bool> InstallAsync(CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await LockAsync(connection, ct).ConfigureAwait(false);
        if (!await InstallAsync(connection, ct).ConfigureAwait(false))
        {
            return false;
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async Task<BiAccessState> StateAsync(CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        return await StateAsync(connection, ct).ConfigureAwait(false);
    }

    public async Task<BiAccessOutcome> EnableAsync(string password, CancellationToken ct)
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

            if (!state.RoleExists)
            {
                // As a member the node may end the connections of the role; it gets no right by it that it does not have.
                await ExecuteAsync(connection, CreateRole, ct).ConfigureAwait(false);
                await ExecuteAsync(connection, $"GRANT {Role} TO CURRENT_USER WITH INHERIT TRUE", ct).ConfigureAwait(false);
            }

            if (!await InstallAsync(connection, ct).ConfigureAwait(false))
            {
                return BiAccessOutcome.NotReady;
            }

            await ExecuteAsync(connection, RoleSettings, ct).ConfigureAwait(false);
            await ExecuteAsync(connection, $"ALTER ROLE {Role} WITH LOGIN CONNECTION LIMIT 10 PASSWORD '{verifier}'", ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        await EndConnectionsAsync(connection, ct).ConfigureAwait(false);
        return BiAccessOutcome.Done;
    }

    public async Task<BiAccessOutcome> DisableAsync(CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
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
        await EndConnectionsAsync(connection, ct).ConfigureAwait(false);
        return BiAccessOutcome.Done;
    }

    private static BiAccessOutcome? Refusal(BiAccessState state) =>
        state.Unsafe ? BiAccessOutcome.RoleUnsafe : !state.CanManage ? BiAccessOutcome.NotAllowed : null;

    private static Task LockAsync(NpgsqlConnection connection, CancellationToken ct) =>
        ExecuteAsync(connection, "SET LOCAL lock_timeout = '5s'; SELECT pg_advisory_xact_lock(hashtext('wp_bi'))", ct);

    /// <summary>The views and the rights on them. An older program than the database leaves the views as the newer one made them (spec STO §6.3).</summary>
    private async Task<bool> InstallAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        if (await gate.IsNewerAsync(ct).ConfigureAwait(false))
        {
            if (await PostgresTables.MissingAsync(connection, Views, [], ct).ConfigureAwait(false) is { Count: > 0 })
            {
                return false;
            }
        }
        else
        {
            if (await PostgresTables.MissingAsync(connection, [.. _parts.Select(p => p.Table)], [], ct).ConfigureAwait(false) is { Count: > 0 })
            {
                return false;
            }

            await ExecuteAsync(connection, $"CREATE SCHEMA IF NOT EXISTS {Schema}", ct).ConfigureAwait(false);
            foreach (var part in _parts)
            {
                await ExecuteAsync(connection, Script(part.Script), ct).ConfigureAwait(false);
            }
        }

        // A role that can do more than it should gets nothing from us.
        if (await StateAsync(connection, ct).ConfigureAwait(false) is { RoleExists: true, Unsafe: false })
        {
            await ExecuteAsync(connection, $"GRANT USAGE ON SCHEMA {Schema} TO {Role}; GRANT SELECT ON {string.Join(", ", Views)} TO {Role}", ct).ConfigureAwait(false);
            await CloseWaysToWriteAsync(connection, ct).ConfigureAwait(false);
        }

        return true;
    }

    private async Task<BiAccessState> StateAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        var ready = await PostgresTables.MissingAsync(connection, Views, [], ct).ConfigureAwait(false) is { Count: 0 };
        await using var command = new NpgsqlCommand($"""
            SELECT r.oid IS NOT NULL,
                   coalesce(r.rolcanlogin, false),
                   coalesce(r.rolsuper OR r.rolcreaterole OR r.rolcreatedb OR r.rolreplication OR r.rolbypassrls
                     OR EXISTS (SELECT 1 FROM pg_auth_members m WHERE m.member = r.oid)
                     OR EXISTS (SELECT 1 FROM pg_shdepend d WHERE d.refclassid = 'pg_authid'::regclass AND d.refobjid = r.oid AND d.deptype = 'o')
                     OR EXISTS (SELECT 1 FROM pg_class c, aclexplode(c.relacl) a
                                WHERE a.grantee = r.oid AND (c.relnamespace IS DISTINCT FROM to_regnamespace('{Schema}')::oid OR a.privilege_type <> 'SELECT')), false),
                   me.rolsuper OR (me.rolcreaterole AND (r.oid IS NULL OR pg_has_role(me.oid, r.oid, 'MEMBER WITH ADMIN OPTION'))),
                   (SELECT count(*) FROM pg_stat_activity s WHERE s.usesysid = r.oid),
                   current_database()::text, current_user::text
            FROM pg_roles me LEFT JOIN pg_roles r ON r.rolname = '{Role}'
            WHERE me.rolname = current_user
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        var canManage = reader.GetBoolean(3);
        return new BiAccessState(Role, ready, reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2), canManage, (int)reader.GetInt64(4),
            canManage ? null : Commands(reader.GetString(5), reader.GetString(6)));
    }

    /// <summary>For a node that may not make roles. psql asks for the password and sends its verifier only.</summary>
    private static BiAccessCommands Commands(string database, string user) => new(
        $"""
        {CreateRole}
        {RoleSettings}
        GRANT TEMPORARY ON DATABASE {Quoted(database)} TO {Quoted(user)};
        REVOKE TEMPORARY ON DATABASE {Quoted(database)} FROM PUBLIC;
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
            await ExecuteAsync(connection, "REVOKE CREATE ON SCHEMA public FROM PUBLIC", ct).ConfigureAwait(false);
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
