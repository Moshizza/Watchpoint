using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Watchpoint.PushRelay.Storage;

/// <summary>
/// Creates and checks the database. Two logins: the owner (<c>ConnectionStrings:PushRelayOwner</c>) only for <c>migrate</c>, and the relay's
/// (<c>ConnectionStrings:PushRelay</c>), which cannot change the structure.
/// </summary>
internal static class DatabaseSetup
{
    public static async Task RunAsync(IConfiguration configuration, CancellationToken ct)
    {
        var owner = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("PushRelayOwner"));
        var relay = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("PushRelay"));
        if (string.IsNullOrEmpty(owner.Username) || string.IsNullOrEmpty(relay.Username) || owner.Username == relay.Username)
        {
            throw new InvalidOperationException("ConnectionStrings:PushRelayOwner and ConnectionStrings:PushRelay must name two different logins.");
        }

        var options = new DbContextOptionsBuilder<RelayDbContext>();
        RelayDbContext.Configure(options, owner.ConnectionString);
        await using var db = new RelayDbContext(options.Options);
        await db.Database.MigrateAsync(ct);

        await CreateLoginAsync(owner.ConnectionString, relay, ct);
        using var quote = new NpgsqlCommandBuilder();
        var login = quote.QuoteIdentifier(relay.Username);
#pragma warning disable EF1002 // The only value is a quoted identifier from the operator's own settings; GRANT takes no parameters.
        await db.Database.ExecuteSqlRawAsync(
            $"""
            GRANT USAGE ON SCHEMA relay TO {login};
            GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA relay TO {login};
            REVOKE INSERT, UPDATE, DELETE ON relay.migrations FROM {login};
            """,
            ct);
#pragma warning restore EF1002
    }

    // The first time there is no login for the relay: it gets the name and the password of the relay's own connection. One that is there
    // stays as it is.
    private static async Task CreateLoginAsync(string owner, NpgsqlConnectionStringBuilder relay, CancellationToken ct)
    {
        await using var source = NpgsqlDataSource.Create(owner);
        await using var question = source.CreateCommand("SELECT format('CREATE ROLE %I LOGIN PASSWORD %L', $1, $2) WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = $1)");
        question.Parameters.Add(new() { Value = relay.Username });
        question.Parameters.Add(new() { Value = relay.Password ?? "" });
        if (await question.ExecuteScalarAsync(ct) is string create)
        {
#pragma warning disable CA2100 // The server itself quoted the two values.
            await using var command = source.CreateCommand(create);
#pragma warning restore CA2100
            await command.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>Refuses to start on a database that is older than the program.</summary>
    public static async Task VerifyAsync(IServiceProvider services, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        if ((await scope.ServiceProvider.GetRequiredService<RelayDbContext>().Database.GetPendingMigrationsAsync(ct)).Any())
        {
            throw new InvalidOperationException("The database is older than the relay: run the relay with \"migrate\" first.");
        }
    }
}
