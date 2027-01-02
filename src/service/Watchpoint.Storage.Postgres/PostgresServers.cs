using System.Globalization;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Watchpoint.Storage.Postgres;

/// <summary>What a server said when it was asked.</summary>
internal enum ServerRole
{
    /// <summary>It did not answer.</summary>
    Silent,

    /// <summary>It follows another one and takes no writes.</summary>
    Standby,

    /// <summary>It takes writes.</summary>
    Primary,
}

/// <summary>The answer of a server: its role, and for a primary its timeline. Each promotion begins a new timeline with a higher number.</summary>
internal readonly record struct ServerState(ServerRole Role, long Timeline);

/// <summary>
/// Which of several servers this process works with (spec STO §7.8): the primary of the newest timeline it knows, and no other one. Pure: it is told what each
/// server answered, and when.
/// </summary>
internal sealed class NewestServer(int count)
{
    /// <summary>After this time without an answer a server is not used any more. Two missed looks; one slow answer is no failure.</summary>
    internal static readonly TimeSpan SilentAfter = TimeSpan.FromSeconds(6);

    private readonly Lock _lock = new();
    private readonly (ServerState State, DateTimeOffset At)[] _servers = new (ServerState, DateTimeOffset)[count];
    private int _used = -1;

    /// <summary>The newest timeline that any server had.</summary>
    public long Timeline { get; private set; }

    /// <summary>The server to work with, or -1.</summary>
    /// <param name="now">The time.</param>
    public int At(DateTimeOffset now)
    {
        lock (_lock)
        {
            return _used >= 0 && now - _servers[_used].At <= SilentAfter ? _used : -1;
        }
    }

    /// <summary>Takes what a server answered.</summary>
    /// <param name="server">The server.</param>
    /// <param name="state">What it said.</param>
    /// <param name="now">The time.</param>
    /// <returns>The server used before and the one used now (-1: none), and whether this one is a primary that a newer one has replaced.</returns>
    public (int Before, int Now, bool Passed) Take(int server, ServerState state, DateTimeOffset now)
    {
        lock (_lock)
        {
            var before = _used;
            if (state.Role == ServerRole.Silent)
            {
                // It keeps its role until it is silent for too long, or another one has a newer timeline.
                return (before, before, false);
            }

            _servers[server] = (state, now);
            if (state.Role == ServerRole.Primary && state.Timeline > Timeline)
            {
                Timeline = state.Timeline;
                _used = server;
            }
            else if (_used == server && state.Role != ServerRole.Primary)
            {
                _used = -1;
            }
            else if (state.Role == ServerRole.Primary && state.Timeline == Timeline
                && (_used < 0 || (_used != server && now - _servers[_used].At > SilentAfter)))
            {
                // The same server under another name, or the one before has come back before anybody was promoted.
                _used = server;
            }

            return (before, _used, state.Role == ServerRole.Primary && state.Timeline < Timeline);
        }
    }
}

/// <summary>
/// The servers of a database that has more than one (spec STO §7.8). Each has a pool of its own, and each is asked every two seconds who it is. Connections are
/// opened to the primary of the newest timeline only: an old primary that nobody has stopped still answers, with old rights and old settings.
/// </summary>
internal sealed partial class PostgresServers : IAsyncDisposable
{
    internal static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(2);

    /// <summary>How long a caller waits for a primary before it is told that there is none. An ordered change is done by then.</summary>
    private static readonly TimeSpan WaitForPrimary = TimeSpan.FromSeconds(3);

    /// <summary>A function per row of the answer: a standby has no place in the log to write to, and the question for it would fail.</summary>
    private const string WhoAreYou = """
        SELECT CASE WHEN pg_is_in_recovery() THEN 0
                    ELSE ('x' || substr(pg_walfile_name(pg_current_wal_insert_lsn()), 1, 8))::bit(32)::bigint END
        """;

    private readonly Server[] _servers;
    private readonly NewestServer _newest;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly string _key;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _watch;
    private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _unasked;
    private volatile TaskCompletionSource _news = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <param name="key">The key of the database, for the log.</param>
    /// <param name="hosts">Host and port of each server.</param>
    /// <param name="build">Makes the source of one server; the callback asks each new connection who it is.</param>
    /// <param name="clock">The clock.</param>
    /// <param name="logger">The log.</param>
    public PostgresServers(string key, IReadOnlyList<(string Host, int Port)> hosts,
        Func<(string Host, int Port), Func<NpgsqlConnection, Task>?, NpgsqlDataSource> build, TimeProvider clock, ILogger logger)
    {
        _key = key;
        _clock = clock;
        _logger = logger;
        _newest = new NewestServer(hosts.Count);
        _servers = [.. hosts.Select((h, i) => new Server($"{h.Host}:{h.Port.ToString(CultureInfo.InvariantCulture)}", build(h, c => CheckAsync(i, c)), build(h, null)))];
        _unasked = _servers.Length;
        _watch = Task.WhenAll(Enumerable.Range(0, _servers.Length).Select(i => Task.Run(() => WatchAsync(i, _stop.Token))));
    }

    /// <summary>A connection for who cannot wait (EF Core makes it long before it opens it): of the server used now, or any one. <see cref="IsNewestAsync"/> looks at it when it is opened.</summary>
    public NpgsqlConnection CreateConnection() => _servers[Math.Max(0, _newest.At(_clock.GetUtcNow()))].Pool.CreateConnection();

    /// <summary>Opens a connection to the primary of the newest timeline.</summary>
    /// <param name="watch">What is done with the connection before it is opened.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>It.</returns>
    /// <exception cref="NpgsqlException">None answers.</exception>
    public async ValueTask<NpgsqlConnection> OpenAsync(Action<NpgsqlConnection> watch, CancellationToken ct)
    {
        while (true)
        {
            var server = await PrimaryAsync(ct).ConfigureAwait(false);
            var connection = _servers[server].Pool.CreateConnection();
            watch(connection);
            try
            {
                await connection.OpenAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            if (_newest.At(_clock.GetUtcNow()) is var now && (now == server || now < 0))
            {
                return connection;
            }

            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Before a connection of <see cref="CreateConnection"/> is opened: whether it is to the primary of the newest timeline.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Whether it may be opened.</returns>
    /// <exception cref="NpgsqlException">There is no primary.</exception>
    public async ValueTask<bool> IsNewestAsync(NpgsqlConnection connection, CancellationToken ct) =>
        _servers[await PrimaryAsync(ct).ConfigureAwait(false)].Address == connection.DataSource;

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _watch.ConfigureAwait(false);
        foreach (var server in _servers)
        {
            await server.Pool.DisposeAsync().ConfigureAwait(false);
            await server.Ask.DisposeAsync().ConfigureAwait(false);
        }

        _stop.Dispose();
    }

    /// <summary>A failure that passes: the callers treat it as a database that does not answer.</summary>
    private static NpgsqlException Gone(string message) => new(message, new SocketException((int)SocketError.NotConnected));

    private static async Task<ServerState> AskAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(WhoAreYou, connection) { CommandTimeout = 3 };
        var timeline = (long)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        return new ServerState(timeline == 0 ? ServerRole.Standby : ServerRole.Primary, timeline);
    }

    private async ValueTask<int> PrimaryAsync(CancellationToken ct)
    {
        // A node that starts knows no timeline yet: it takes none before all servers were asked once, or the first answer of an old primary would count.
        await _asked.Task.WaitAsync(ct).ConfigureAwait(false);

        var began = _clock.GetTimestamp();
        while (true)
        {
            // Taken before the look: news that come in between are not missed.
            var news = _news.Task;
            if (_newest.At(_clock.GetUtcNow()) is var server and >= 0)
            {
                return server;
            }

            var left = WaitForPrimary - _clock.GetElapsedTime(began);
            if (left <= TimeSpan.Zero)
            {
                throw Gone("None of the database servers answers as the primary.");
            }

            try
            {
                await news.WaitAsync(left, _clock, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Said above.
            }
        }
    }

    /// <summary>Each new connection of a pool says who it is before it is used.</summary>
    private async Task CheckAsync(int server, NpgsqlConnection connection)
    {
        var state = await AskAsync(connection, _stop.Token).ConfigureAwait(false);
        Take(server, state);
        if (state.Role != ServerRole.Primary || state.Timeline < _newest.Timeline)
        {
            throw Gone("This database server is not the primary any more.");
        }
    }

    private void Take(int server, ServerState state)
    {
        var (before, now, passed) = _newest.Take(server, state, _clock.GetUtcNow());
        if (before != now)
        {
            if (before >= 0)
            {
                // Idle connections are closed now, the others when they are given back.
                _servers[before].Pool.Clear();
            }

            if (now >= 0)
            {
                LogPrimary(_logger, _key, _servers[now].Name, _newest.Timeline);
            }
            else
            {
                LogNone(_logger, _key, _servers[before].Name);
            }
        }

        if (passed && !_servers[server].Passed)
        {
            LogPassed(_logger, _key, _servers[server].Name, state.Timeline, _newest.Timeline);
        }

        if (state.Role != ServerRole.Silent)
        {
            _servers[server].Passed = passed;
            Interlocked.Exchange(ref _news, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        }
    }

    /// <summary>Asks one server on a connection of its own. Each has its own loop: one that does not answer holds up nobody.</summary>
    private async Task WatchAsync(int server, CancellationToken ct)
    {
        NpgsqlConnection? connection = null;
        try
        {
            for (var first = true; ; first = false)
            {
                var began = _clock.GetTimestamp();
                try
                {
                    if (connection is null)
                    {
                        connection = _servers[server].Ask.CreateConnection();
                        await connection.OpenAsync(ct).ConfigureAwait(false);
                    }

                    Take(server, await AskAsync(connection, ct).ConfigureAwait(false));
                }
#pragma warning disable CA1031 // Whatever it is, the server has not answered, and the next look comes.
                catch (Exception) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
                {
                    if (connection is not null)
                    {
                        await connection.DisposeAsync().ConfigureAwait(false);
                        connection = null;
                    }

                    Take(server, default);
                }

                if (first && Interlocked.Decrement(ref _unasked) == 0)
                {
                    _asked.TrySetResult();
                }

                var left = LookEvery - _clock.GetElapsedTime(began);
                if (left > TimeSpan.Zero)
                {
                    await Task.Delay(left, _clock, ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // The node stops.
        }
        finally
        {
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    [LoggerMessage(EventId = 1240, Level = LogLevel.Information, Message = "Database {Key} is used on server {Server} (timeline {Timeline})")]
    private static partial void LogPrimary(ILogger logger, string key, string server, long timeline);

    [LoggerMessage(EventId = 1241, Level = LogLevel.Warning, Message = "Server {Server} of database {Key} is not the primary any more, and no other one is yet")]
    private static partial void LogNone(ILogger logger, string key, string server);

    [LoggerMessage(EventId = 1242, Level = LogLevel.Error,
        Message = "Server {Server} of database {Key} still answers as the primary with the old timeline {Timeline}; timeline {Newest} is in use and this server is not")]
    private static partial void LogPassed(ILogger logger, string key, string server, long timeline, long newest);

    private sealed class Server(string name, NpgsqlDataSource pool, NpgsqlDataSource ask)
    {
        public string Name { get; } = name;

        /// <summary>As a connection of the pool gives it while it is closed: its <c>Host</c> is empty then.</summary>
        public string Address { get; } = AddressOf(pool);

        /// <summary>What the product works with.</summary>
        public NpgsqlDataSource Pool { get; } = pool;

        /// <summary>Only for the question who it is.</summary>
        public NpgsqlDataSource Ask { get; } = ask;

        /// <summary>It was told in the log that it is an old primary.</summary>
        public bool Passed { get; set; }

        private static string AddressOf(NpgsqlDataSource pool)
        {
            using var connection = pool.CreateConnection();
            return connection.DataSource;
        }
    }
}
