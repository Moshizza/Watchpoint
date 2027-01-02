using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Storage.Postgres;

/// <summary>One <see cref="PostgresSource"/> per database definition (spec STO §5.1).</summary>
internal sealed class PostgresDataSources(IDatabasePasswordProvider passwords, TimeProvider? clock = null, ILogger<PostgresDataSources>? logger = null) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<PostgresSource>> _sources = new(StringComparer.Ordinal);

    public PostgresSource Get(DatabaseDefinition db) =>
        _sources.GetOrAdd(db.Key, _ => new Lazy<PostgresSource>(() => Build(db))).Value;

    public async ValueTask DisposeAsync()
    {
        foreach (var source in _sources.Values.Where(s => s.IsValueCreated))
        {
            await source.Value.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal static NpgsqlConnectionStringBuilder ConnectionString(DatabaseDefinition db)
    {
        var hosts = new List<string> { db.Host.Contains(':', StringComparison.Ordinal) && !db.Host.StartsWith('[') ? $"[{db.Host}]" : db.Host };
        hosts.AddRange(db.AdditionalHosts);
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = string.Join(',', hosts),
            Port = db.Port,
            Database = db.Database,
            Username = db.Username,
            ApplicationName = "watchpoint",
            Pooling = true,
            MaxPoolSize = db.MaxPoolSize,
            Timeout = 15,
            CommandTimeout = 30,
            KeepAlive = 30,
            SslMode = db.Tls switch
            {
                TlsMode.Disable => SslMode.Disable,
                TlsMode.Prefer => SslMode.Prefer,
                TlsMode.Require => SslMode.Require,
                TlsMode.VerifyCa => SslMode.VerifyCA,
                TlsMode.VerifyFull => SslMode.VerifyFull,
                _ => throw new ArgumentOutOfRangeException(nameof(db)),
            },
        };
        if (db.AdditionalHosts.Count > 0)
        {
            builder.TargetSessionAttributes = "primary";

            // A write that hangs on a server that is gone must be over when the other one takes its place, and not half a minute later. A commit waits
            // up to 7 s for a standby that has just lost its network (ADR-006 §4.1).
            // The driver asks a server to end a command on a new connection first, and waits as long for that as for any other one.
            builder.CommandTimeout = 20;
            builder.Timeout = 5;
            builder.GssEncryptionMode = GssEncryptionMode.Disable; // else each attempt is made twice where Kerberos is at hand
            builder.TcpKeepAlive = true;
            builder.TcpKeepAliveTime = 10;
            builder.TcpKeepAliveInterval = 2;
        }

        if (!string.IsNullOrWhiteSpace(db.ExtraOptions))
        {
            // Extra options are applied last: they may override the defaults above (e.g. Timeout for tests).
            var extra = new NpgsqlConnectionStringBuilder(db.ExtraOptions);
            foreach (var key in extra.Keys)
            {
                if (!string.Equals(key, "Password", StringComparison.OrdinalIgnoreCase))
                {
                    builder[key] = extra[key];
                }
            }
        }

        return builder;
    }

    /// <summary>The settings for one of several servers: without the choice among them, which is ours.</summary>
    internal static IReadOnlyList<NpgsqlConnectionStringBuilder> PerServer(DatabaseDefinition db)
    {
        var all = ConnectionString(db);
        return [.. (all.Host ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(host =>
        {
            var (name, port) = HostAndPort(host, all.Port);
            var one = new NpgsqlConnectionStringBuilder(all.ConnectionString) { Host = name, Port = port };

            // Else a server with the setting "off" answers every write without waiting for the other one, and says nothing. As an option of the start it
            // counts more than what the server, the database or the user has, and it stays when the pool resets the connection.
            one.Options = $"{one.Options} -c synchronous_commit=on".TrimStart();
            one.Remove("Target Session Attributes");
            one.Remove("Load Balance Hosts");
            return one;
        })];
    }

    private static (string Host, int Port) HostAndPort(string host, int port)
    {
        var colon = host.LastIndexOf(':');

        // An IPv6 address has more than one colon, and brackets when a port follows.
        return colon > 0 && (host[colon - 1] == ']' || host.IndexOf(':', StringComparison.Ordinal) == colon)
            && int.TryParse(host.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var own)
            ? (host[..colon], own)
            : (host, port);
    }

    private PostgresSource Build(DatabaseDefinition db)
    {
        if (db.AdditionalHosts.Count == 0)
        {
            return new PostgresSource(Build(db, ConnectionString(db), null));
        }

        var servers = PerServer(db).DistinctBy(s => (s.Host, s.Port)).ToDictionary(s => (s.Host!, s.Port));
        return new PostgresSource(new PostgresServers(db.Key, [.. servers.Keys], (server, check) =>
        {
            var settings = servers[server];
            if (check is null)
            {
                // One connection that only asks who the server is. It gives up soon, and does not wait for an answer to its giving up.
                settings = new NpgsqlConnectionStringBuilder(settings.ConnectionString) { Pooling = false, Timeout = 3, CancellationTimeout = -1, ApplicationName = "watchpoint-watch" };
            }

            return Build(db, settings, check);
        }, clock ?? TimeProvider.System, logger ?? NullLogger<PostgresDataSources>.Instance), Build(db, servers.Values.First(), null));
    }

    private NpgsqlDataSource Build(DatabaseDefinition db, NpgsqlConnectionStringBuilder settings, Func<NpgsqlConnection, Task>? check)
    {
        var builder = new NpgsqlDataSourceBuilder(settings.ConnectionString) { Name = $"watchpoint:{db.Key}" };
        builder.UsePasswordProvider(
            _ => throw new NotSupportedException("Watchpoint opens database connections asynchronously only."),
            async (_, ct) => await passwords.GetPasswordAsync(db, ct).ConfigureAwait(false) ?? string.Empty);
        if (check is not null)
        {
            builder.UsePhysicalConnectionInitializer(_ => throw new NotSupportedException("Watchpoint opens database connections asynchronously only."), check);
        }

        return builder.Build();
    }
}
