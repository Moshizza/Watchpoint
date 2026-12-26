using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Watchpoint.Portal.Storage;

/// <summary>
/// Creates and checks the database. Two logins: the owner (<c>ConnectionStrings:PortalOwner</c>) only for <c>migrate</c>, and the
/// portal's (<c>ConnectionStrings:Portal</c>), which cannot change the structure or a line of the audit.
/// </summary>
internal static class DatabaseSetup
{
    public static async Task RunAsync(IConfiguration configuration, CancellationToken ct)
    {
        var owner = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("PortalOwner"));
        var portal = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("Portal"));
        if (string.IsNullOrEmpty(owner.Username) || string.IsNullOrEmpty(portal.Username) || owner.Username == portal.Username)
        {
            throw new InvalidOperationException("ConnectionStrings:PortalOwner and ConnectionStrings:Portal must name two different logins.");
        }

        var options = new DbContextOptionsBuilder<PortalDbContext>();
        PortalDbContext.Configure(options, owner.ConnectionString);
        await using var db = new PortalDbContext(options.Options);
        await db.Database.MigrateAsync(ct);

        await CreateLoginAsync(owner.ConnectionString, portal, ct);
        using var quote = new NpgsqlCommandBuilder();
        var login = quote.QuoteIdentifier(portal.Username);
#pragma warning disable EF1002 // The only value is a quoted identifier from the operator's own settings; GRANT takes no parameters.
        await db.Database.ExecuteSqlRawAsync(
            $"""
            GRANT USAGE ON SCHEMA portal TO {login};
            GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA portal TO {login};
            REVOKE UPDATE, DELETE ON portal.audit FROM {login};
            REVOKE INSERT, UPDATE, DELETE ON portal.migrations FROM {login};
            """,
            ct);
#pragma warning restore EF1002
    }

    // The first time there is no login for the portal: it gets the name and the password of the portal's own connection. One that is there
    // stays as it is.
    private static async Task CreateLoginAsync(string owner, NpgsqlConnectionStringBuilder portal, CancellationToken ct)
    {
        await using var source = NpgsqlDataSource.Create(owner);
        await using var question = source.CreateCommand("SELECT format('CREATE ROLE %I LOGIN PASSWORD %L', $1, $2) WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = $1)");
        question.Parameters.Add(new() { Value = portal.Username });
        question.Parameters.Add(new() { Value = portal.Password ?? "" });
        if (await question.ExecuteScalarAsync(ct) is string create)
        {
#pragma warning disable CA2100 // The server itself quoted the two values.
            await using var command = source.CreateCommand(create);
#pragma warning restore CA2100
            await command.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>Refuses to start on a database that is older than the program, or with a login that could rewrite the audit.</summary>
    public static async Task VerifyAsync(IServiceProvider services, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
        if ((await db.Database.GetPendingMigrationsAsync(ct)).Any())
        {
            throw new InvalidOperationException("The database is older than the portal: run the portal with \"migrate\" first.");
        }

        var tooMuch = await db.Database.SqlQueryRaw<bool>(
            """SELECT has_table_privilege('portal.audit', 'UPDATE') OR has_table_privilege('portal.audit', 'DELETE') OR has_table_privilege('portal.audit', 'TRUNCATE') AS "Value" """)
            .SingleAsync(ct);
        if (tooMuch)
        {
            throw new InvalidOperationException("The login of ConnectionStrings:Portal can change the audit: use the login that \"migrate\" prepared, not the owner.");
        }
    }
}
