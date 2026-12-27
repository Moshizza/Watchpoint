using Google.Protobuf;
using Microsoft.Data.Sqlite;
using Watchpoint.IntegrationHost.Context;
using Watchpoint.Integrations.HostProtocol;

namespace Watchpoint.IntegrationHost.Remote;

/// <summary>Limits of the remote host's observation buffer (<c>Hosts:BufferMaxMb</c>, <c>Hosts:BufferMaxAge</c>, IHO §10).</summary>
/// <param name="MaxBytes">Size limit of the buffered observations (512 MiB).</param>
/// <param name="MaxAge">Age beyond which buffered events are dropped (7 days).</param>
internal sealed record BufferLimits(long MaxBytes, TimeSpan MaxAge)
{
    public static BufferLimits Default { get; } = new(512L * 1024 * 1024, TimeSpan.FromDays(7));
}

/// <summary>An observation read back from the buffer.</summary>
/// <param name="Seq">Its sequence number (order of reporting).</param>
/// <param name="ConnectionId">The connection that reported it.</param>
/// <param name="Item">The observation; its source time is the buffered time when the connector gave none.</param>
/// <param name="Offline">Whether it was buffered while the link to the node was down.</param>
internal sealed record BufferedObservation(long Seq, string ConnectionId, Observation Item, bool Offline);

/// <summary>
/// The remote host's durable observation buffer (IHO §10): a SQLite database in WAL mode, <c>&lt;data&gt;/buffer.db</c>. Every
/// observation is written here before it is sent, and deleted when the node acknowledges it, so a host restart or a long link
/// outage loses nothing within the limits. Beyond <see cref="BufferLimits.MaxBytes"/>, property and health reports are coalesced to
/// the latest per (connection, device, path); then the oldest events, then the oldest of anything, are dropped. Events older than
/// <see cref="BufferLimits.MaxAge"/> are dropped. Drops are counted until reported (<see cref="TakeDropped"/>). Only what connectors
/// report is stored here: never a secret.
/// </summary>
internal sealed class ObservationBuffer : IDisposable
{
    /// <summary>Estimated bytes per row beyond the serialized observation (keys, index entries).</summary>
    public const int RowOverhead = 64;

    private const int Coalescible = 0;
    private const int EventKind = 1;
    private const int Other = 2;
    private readonly Lock _lock = new();
    private readonly SqliteConnection _db;
    private BufferLimits _limits;
    private readonly TimeProvider _time;
    private long _nextSeq;
    private long _bytes;
    private long _count;
    private long _dropped;
    private long _storeWrites;

    // Connections that lost events here since a node was last there: what they store must not hide these.
    private readonly HashSet<string> _lossy = new(StringComparer.Ordinal);
    private DateTimeOffset _lastAgeCheck = DateTimeOffset.MinValue;

    public ObservationBuffer(string path, BufferLimits limits, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(path);
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        Path = path;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _db.Open();
        Execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;");
        Execute("""
            CREATE TABLE IF NOT EXISTS observations (
                seq INTEGER PRIMARY KEY, connection TEXT NOT NULL, kind INTEGER NOT NULL, key TEXT NOT NULL,
                at INTEGER NOT NULL, size INTEGER NOT NULL, offline INTEGER NOT NULL, item BLOB NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_observations_key ON observations (kind, connection, key, seq);
            CREATE TABLE IF NOT EXISTS store_writes (
                connection TEXT NOT NULL, key TEXT NOT NULL, slot INTEGER NOT NULL, value BLOB NULL, known TEXT NOT NULL,
                after_seq INTEGER NOT NULL, at INTEGER NOT NULL, PRIMARY KEY (connection, key, slot));
            CREATE TABLE IF NOT EXISTS counters (name TEXT PRIMARY KEY, value INTEGER NOT NULL);
            """);
        using var stats = Command("SELECT MAX(COALESCE(MAX(seq), 0), (SELECT COALESCE(MAX(after_seq), 0) FROM store_writes)), COUNT(*), COALESCE(SUM(size), 0) FROM observations");
        using (var reader = stats.ExecuteReader())
        {
            reader.Read();
            _nextSeq = reader.GetInt64(0) + 1;
            _count = reader.GetInt64(1);
            _bytes = reader.GetInt64(2);
        }

        CountStoreWrites();
        using var dropped = Command("SELECT value FROM counters WHERE name = 'dropped'");
        _dropped = dropped.ExecuteScalar() is long value ? value : 0;
    }

    /// <summary>Gets the database file.</summary>
    public string Path { get; }

    /// <summary>Gets or sets the limits (the node sends its own in <c>Welcome</c>); applied at the next write.</summary>
    public BufferLimits Limits
    {
        get
        {
            lock (_lock)
            {
                return _limits;
            }
        }

        set
        {
            ArgumentNullException.ThrowIfNull(value);
            lock (_lock)
            {
                _limits = value;
            }
        }
    }

    /// <summary>Gets the observations buffered.</summary>
    public long Count
    {
        get
        {
            lock (_lock)
            {
                return _count;
            }
        }
    }

    /// <summary>Gets the estimated size of the buffered observations.</summary>
    public long Bytes
    {
        get
        {
            lock (_lock)
            {
                return _bytes;
            }
        }
    }

    /// <summary>Gets the observations dropped (limits) and not yet reported.</summary>
    public long Dropped
    {
        get
        {
            lock (_lock)
            {
                return _dropped;
            }
        }
    }

    /// <summary>Gets the sequence number the next appended observation gets.</summary>
    public long NextSeq
    {
        get
        {
            lock (_lock)
            {
                return _nextSeq;
            }
        }
    }

    /// <summary>
    /// Writes observations in one transaction (durable when it returns) and applies the limits. A report without a source time
    /// gets the buffered time, so it keeps its place in histories when it is replayed late.
    /// </summary>
    /// <param name="items">The observations, in reporting order, with their connection.</param>
    /// <param name="offline">Whether the link to the node is down.</param>
    /// <returns>The sequence number of the last one (0 when none).</returns>
    public long Append(IReadOnlyList<(string ConnectionId, Observation Item)> items, bool offline)
    {
        ArgumentNullException.ThrowIfNull(items);
        lock (_lock)
        {
            if (items.Count == 0)
            {
                return _nextSeq - 1;
            }

            var now = _time.GetUtcNow();
            var nowUs = now.ToUnixTimeMilliseconds() * 1000;
            using (var transaction = _db.BeginTransaction())
            {
                using var insert = Command("INSERT INTO observations (seq, connection, kind, key, at, size, offline, item) VALUES ($seq, $connection, $kind, $key, $at, $size, $offline, $item)");
                insert.Transaction = transaction;
                var seq = insert.Parameters.Add("$seq", SqliteType.Integer);
                var connection = insert.Parameters.Add("$connection", SqliteType.Text);
                var kind = insert.Parameters.Add("$kind", SqliteType.Integer);
                var key = insert.Parameters.Add("$key", SqliteType.Text);
                var at = insert.Parameters.Add("$at", SqliteType.Integer);
                var size = insert.Parameters.Add("$size", SqliteType.Integer);
                insert.Parameters.AddWithValue("$offline", offline ? 1 : 0);
                var item = insert.Parameters.Add("$item", SqliteType.Blob);
                foreach (var (connectionId, observation) in items)
                {
                    StampSourceTime(observation, nowUs);
                    var bytes = observation.ToByteArray();
                    var (k, coalesceKey) = Classify(observation);
                    seq.Value = _nextSeq++;
                    connection.Value = connectionId;
                    kind.Value = k;
                    key.Value = coalesceKey;
                    at.Value = nowUs;
                    size.Value = bytes.Length + RowOverhead;
                    item.Value = bytes;
                    insert.ExecuteNonQuery();
                    _bytes += bytes.Length + RowOverhead;
                    _count++;
                }

                transaction.Commit();
            }

            ApplyLimits(now);
            return _nextSeq - 1;
        }
    }

    /// <summary>Reads, in order, up to <paramref name="max"/> observations after <paramref name="afterSeq"/> of the given connections (all when <see langword="null"/>).</summary>
    public IReadOnlyList<BufferedObservation> Read(long afterSeq, int max, IReadOnlyCollection<string>? connections = null, IReadOnlyCollection<long>? except = null)
    {
        lock (_lock)
        {
            var filter = connections is null ? string.Empty : " AND connection IN (SELECT value FROM json_each($connections))";
            if (except is { Count: > 0 })
            {
                filter += " AND seq NOT IN (SELECT value FROM json_each($except))";
            }

            using var read = Command($"SELECT seq, connection, offline, item FROM observations WHERE seq > $after{filter} ORDER BY seq LIMIT $max");
            read.Parameters.AddWithValue("$after", afterSeq);
            if (except is { Count: > 0 })
            {
                read.Parameters.AddWithValue("$except", "[" + string.Join(',', except) + "]");
            }

            read.Parameters.AddWithValue("$max", max);
            if (connections is not null)
            {
                read.Parameters.AddWithValue("$connections", System.Text.Json.JsonSerializer.Serialize(connections));
            }

            var result = new List<BufferedObservation>();
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                result.Add(new BufferedObservation(reader.GetInt64(0), reader.GetString(1), Observation.Parser.ParseFrom((byte[])reader[3]), reader.GetInt64(2) != 0));
            }

            return result;
        }
    }

    /// <summary>The node acknowledged these observations: they are deleted.</summary>
    public void Delete(IReadOnlyList<long> seqs)
    {
        ArgumentNullException.ThrowIfNull(seqs);
        lock (_lock)
        {
            if (seqs.Count == 0)
            {
                return;
            }

            using var transaction = _db.BeginTransaction();
            using var delete = Command("DELETE FROM observations WHERE seq = $seq RETURNING size");
            delete.Transaction = transaction;
            var seq = delete.Parameters.Add("$seq", SqliteType.Integer);
            foreach (var s in seqs)
            {
                seq.Value = s;
                if (delete.ExecuteScalar() is long size)
                {
                    _bytes -= size;
                    _count--;
                }
            }

            transaction.Commit();
        }
    }

    /// <summary>
    /// The link was found lost: everything still buffered is unacknowledged and reaches the node late, so it is replayed,
    /// including what was buffered before the loss was noticed (a silent cut is seen only at the keepalive timeout).
    /// </summary>
    public void MarkOffline()
    {
        lock (_lock)
        {
            using var update = Command("UPDATE observations SET offline = 1 WHERE offline = 0");
            update.ExecuteNonQuery();
        }
    }

    /// <summary>The lowest sequence number still buffered, or <see cref="long.MaxValue"/>.</summary>
    public long FirstSeq()
    {
        lock (_lock)
        {
            using var first = Command("SELECT MIN(seq) FROM observations");
            return first.ExecuteScalar() is long seq ? seq : long.MaxValue;
        }
    }

    /// <summary>The connections that have observations buffered.</summary>
    public IReadOnlyList<string> Connections()
    {
        lock (_lock)
        {
            using var read = Command("SELECT DISTINCT connection FROM observations");
            using var reader = read.ExecuteReader();
            var result = new List<string>();
            while (reader.Read())
            {
                result.Add(reader.GetString(0));
            }

            return result;
        }
    }

    /// <summary>The most bytes (keys and values) of store writes kept for a connection: what the node takes for one (IRT §8).</summary>
    public const int MaxStoreBytes = 1024 * 1024;

    /// <summary>The largest value kept (IRT §8).</summary>
    public const int MaxStoreValueBytes = 64 * 1024;

    private const int MaxKnown = 16;

    /// <summary>Gets whether store writes wait for a node.</summary>
    public bool HasStoreWrites => Interlocked.Read(ref _storeWrites) > 0;

    /// <summary>A node is there: from now on it confirms what the connections report.</summary>
    public void LinkUp()
    {
        lock (_lock)
        {
            _lossy.Clear();
        }
    }

    // Slot 0 is the write that goes next. It stays as it is until the node has it, so new writes of a connection that always has something
    // unconfirmed do not push it back for ever. Slot 1 is the last write after it; those in between are not needed.
    private const string Newest = "slot = (SELECT MAX(slot) FROM store_writes n WHERE n.connection = store_writes.connection AND n.key = store_writes.key)";

    /// <summary>The last write of a key that no node has taken yet, with what the node can have now.</summary>
    public StoreWrite? StoreWrite(string connection, string key)
    {
        lock (_lock)
        {
            return _storeWrites == 0 ? null : StoreWrites("connection = $connection AND key = $key AND " + Newest, connection, key).FirstOrDefault();
        }
    }

    /// <summary>The next write of each key behind which nothing the connection reported before is left here: the node has confirmed it all.</summary>
    public IReadOnlyList<StoreWrite> ConfirmedStoreWrites(string connection)
    {
        lock (_lock)
        {
            return StoreWrites("""
                connection = $connection AND slot = 0 AND NOT EXISTS (SELECT 1 FROM observations o
                    WHERE o.connection = store_writes.connection AND o.seq <= store_writes.after_seq)
                """, connection, null);
        }
    }

    /// <summary>
    /// Keeps a write (the one that goes next and the last one of a key), behind the observations reported before it. False when it is too much. After events
    /// of the connection were dropped nothing is kept, though the answer is true: the next instance begins before them.
    /// </summary>
    public bool TryKeepStoreWrite(string connection, StoreWrite write)
    {
        ArgumentNullException.ThrowIfNull(write);
        lock (_lock)
        {
            if (_lossy.Contains(connection))
            {
                return true;
            }

            var others = StoreWrites("connection = $connection AND " + Newest, connection, null).Where(w => w.Key != write.Key).Sum(w => w.Key.Length + (w.Value?.Length ?? 0));
            if (write.Value?.Length > MaxStoreValueBytes || others + write.Key.Length + (write.Value?.Length ?? 0) > MaxStoreBytes)
            {
                return false;
            }

            using var save = Command("""
                INSERT INTO store_writes (connection, key, slot, value, known, after_seq, at)
                VALUES ($connection, $key, (SELECT COUNT(*) > 0 FROM store_writes WHERE connection = $connection AND key = $key), $value, $known, $after, $at)
                ON CONFLICT (connection, key, slot) DO UPDATE SET value = excluded.value, after_seq = excluded.after_seq, at = excluded.at
                """);
            save.Parameters.AddWithValue("$connection", connection);
            save.Parameters.AddWithValue("$key", write.Key);
            save.Parameters.AddWithValue("$value", (object?)write.Value ?? DBNull.Value);
            save.Parameters.AddWithValue("$known", KnownText(write.Known));
            save.Parameters.AddWithValue("$after", _nextSeq - 1);
            save.Parameters.AddWithValue("$at", _time.GetUtcNow().ToUnixTimeMilliseconds() * 1000);
            save.ExecuteNonQuery();
            CountStoreWrites();
            return true;
        }
    }

    /// <summary>Remembers one more value the node can have (it is about to be sent).</summary>
    public void KnowStoreValue(string connection, string key, byte[] hash)
    {
        lock (_lock)
        {
            if (StoreWrite(connection, key) is not { } write || write.Knows(hash))
            {
                return;
            }

            using var save = Command("UPDATE store_writes SET known = $known WHERE connection = $connection AND key = $key AND slot = 0");
            save.Parameters.AddWithValue("$known", KnownText([.. write.Known, hash]));
            save.Parameters.AddWithValue("$connection", connection);
            save.Parameters.AddWithValue("$key", key);
            save.ExecuteNonQuery();
        }
    }

    /// <summary>The node has the write that went next: the last one after it, if any, goes next now.</summary>
    public void StoreWriteTaken(string connection, string key, byte[] hash)
    {
        lock (_lock)
        {
            using var transaction = _db.BeginTransaction();
            foreach (var sql in new[]
            {
                "DELETE FROM store_writes WHERE connection = $connection AND key = $key AND slot = 0",
                "UPDATE store_writes SET slot = 0, known = $known WHERE connection = $connection AND key = $key",
            })
            {
                using var change = Command(sql);
                change.Transaction = transaction;
                change.Parameters.AddWithValue("$connection", connection);
                change.Parameters.AddWithValue("$key", key);
                change.Parameters.AddWithValue("$known", KnownText([hash]));
                change.ExecuteNonQuery();
            }

            transaction.Commit();
            CountStoreWrites();
        }
    }

    /// <summary>The node will never take the writes of a key, or has another value that counts.</summary>
    public void DeleteStoreWrite(string connection, string key)
    {
        lock (_lock)
        {
            if (_storeWrites == 0)
            {
                return;
            }

            using var delete = Command("DELETE FROM store_writes WHERE connection = $connection AND key = $key");
            delete.Parameters.AddWithValue("$connection", connection);
            delete.Parameters.AddWithValue("$key", key);
            delete.ExecuteNonQuery();
            CountStoreWrites();
        }
    }

    private List<StoreWrite> StoreWrites(string where, string connection, string? key)
    {
        using var read = Command($"SELECT key, value, (SELECT f.known FROM store_writes f WHERE f.connection = store_writes.connection AND f.key = store_writes.key AND f.slot = 0) FROM store_writes WHERE {where} ORDER BY key");
        read.Parameters.AddWithValue("$connection", connection);
        if (key is not null)
        {
            read.Parameters.AddWithValue("$key", key);
        }

        List<StoreWrite> result = [];
        using var reader = read.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new StoreWrite(reader.GetString(0), reader.IsDBNull(1) ? null : (byte[])reader[1], [.. reader.GetString(2).Split(',').Select(Convert.FromHexString)]));
        }

        return result;
    }

    private static string KnownText(IReadOnlyList<byte[]> known) => string.Join(',', known.TakeLast(MaxKnown).Select(Convert.ToHexString));

    private void CountStoreWrites()
    {
        using var count = Command("SELECT COUNT(*) FROM store_writes");
        Interlocked.Exchange(ref _storeWrites, (long)count.ExecuteScalar()!);
    }

    /// <summary>Drops every observation of a connection (no longer on this host); they are counted as dropped.</summary>
    public long DropConnection(string connectionId)
    {
        lock (_lock)
        {
            return Drop("connection = $connection", ("$connection", connectionId));
        }
    }

    /// <summary>Returns the dropped count and resets it (it was reported to the node).</summary>
    public long TakeDropped()
    {
        lock (_lock)
        {
            var dropped = _dropped;
            _dropped = 0;
            SaveDropped();
            return dropped;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _db.Dispose();
        }
    }

    /// <summary>The kind of an observation for the limits, and its coalescing key (latest value per connection and key).</summary>
    private static (int Kind, string Key) Classify(Observation item) => item.BodyCase switch
    {
        Observation.BodyOneofCase.Property => (Coalescible, "p|" + Device(item.Property.Device) + "|" + item.Property.Path),
        Observation.BodyOneofCase.DeviceHealth => (Coalescible, "h|" + Device(item.DeviceHealth.Device)),
        Observation.BodyOneofCase.ServerHealth => (Coalescible, "s|" + item.ServerHealth.ServerNativeId),
        Observation.BodyOneofCase.ServerProperty => (Coalescible, "sp|" + item.ServerProperty.ServerNativeId + "|" + item.ServerProperty.Path),
        Observation.BodyOneofCase.Event => (EventKind, string.Empty),
        _ => (Other, string.Empty),
    };

    private static string Device(DeviceKey? device) => device is null ? string.Empty : device.ServerNativeId + "|" + device.NativeId;

    private static void StampSourceTime(Observation item, long nowUs)
    {
        if (item.BodyCase == Observation.BodyOneofCase.Property && !item.Property.HasSourceTimeUs)
        {
            item.Property.SourceTimeUs = nowUs;
        }
        else if (item.BodyCase == Observation.BodyOneofCase.Event && !item.Event.HasSourceTimeUs)
        {
            item.Event.SourceTimeUs = nowUs;
        }
    }

    private void ApplyLimits(DateTimeOffset now)
    {
        // Age: events beyond BufferMaxAge (checked at most once a minute).
        if (now - _lastAgeCheck >= TimeSpan.FromMinutes(1))
        {
            _lastAgeCheck = now;
            Drop("kind = $kind AND at < $before", ("$kind", EventKind), ("$before", (now - _limits.MaxAge).ToUnixTimeMilliseconds() * 1000));

            // The writes of a connection that is deleted, or runs elsewhere: nobody comes for them.
            using var old = Command("""
                DELETE FROM store_writes WHERE NOT EXISTS (SELECT 1 FROM store_writes n
                    WHERE n.connection = store_writes.connection AND n.key = store_writes.key AND n.at >= $before)
                """);
            old.Parameters.AddWithValue("$before", (now - _limits.MaxAge).ToUnixTimeMilliseconds() * 1000);
            if (old.ExecuteNonQuery() > 0)
            {
                CountStoreWrites();
            }
        }

        if (_bytes <= _limits.MaxBytes)
        {
            return;
        }

        // Size: latest value per (connection, key) of properties and health; then the oldest events; then the oldest of anything.
        Drop("""
            kind = $kind AND EXISTS (SELECT 1 FROM observations n
                WHERE n.kind = observations.kind AND n.connection = observations.connection AND n.key = observations.key AND n.seq > observations.seq)
            """, ("$kind", Coalescible));
        var target = _limits.MaxBytes * 9 / 10;
        foreach (var condition in new[] { $"kind = {EventKind}", "1 = 1" })
        {
            if (_bytes <= target)
            {
                break;
            }

            var excess = _bytes - target;
            long cutoff = -1;
            long sum = 0;
            using (var read = Command($"SELECT seq, size FROM observations WHERE {condition} ORDER BY seq"))
            using (var reader = read.ExecuteReader())
            {
                while (sum < excess && reader.Read())
                {
                    cutoff = reader.GetInt64(0);
                    sum += reader.GetInt64(1);
                }
            }

            if (cutoff >= 0)
            {
                Drop($"{condition} AND seq <= $cutoff", ("$cutoff", cutoff));
            }
        }
    }

    private long Drop(string where, params (string Name, object Value)[] parameters)
    {
        using var transaction = _db.BeginTransaction();
        using var delete = Command($"DELETE FROM observations WHERE {where} RETURNING size, connection, kind");
        delete.Transaction = transaction;
        foreach (var (name, value) in parameters)
        {
            delete.Parameters.AddWithValue(name, value);
        }

        long count = 0;
        HashSet<string> lost = new(StringComparer.Ordinal);
        using (var reader = delete.ExecuteReader())
        {
            while (reader.Read())
            {
                _bytes -= reader.GetInt64(0);
                count++;
                if (reader.GetInt64(2) == EventKind)
                {
                    lost.Add(reader.GetString(1));
                }
            }
        }

        _count -= count;
        _dropped += count;
        if (count > 0)
        {
            SaveDropped(transaction);
        }

        foreach (var connection in lost)
        {
            // The events are only in the source now: a cursor behind them reads them again there.
            using var forget = Command("DELETE FROM store_writes WHERE connection = $connection");
            forget.Transaction = transaction;
            forget.Parameters.AddWithValue("$connection", connection);
            forget.ExecuteNonQuery();
        }

        transaction.Commit();
        if (lost.Count > 0)
        {
            _lossy.UnionWith(lost);
            CountStoreWrites();
        }

        return count;
    }

    private void SaveDropped(SqliteTransaction? transaction = null)
    {
        using var save = Command("INSERT INTO counters (name, value) VALUES ('dropped', $value) ON CONFLICT (name) DO UPDATE SET value = excluded.value");
        save.Transaction = transaction;
        save.Parameters.AddWithValue("$value", _dropped);
        save.ExecuteNonQuery();
    }

    /// <summary>A command for SQL made of this class's constant fragments only; every value is a parameter.</summary>
    private SqliteCommand Command(string sql)
    {
        var command = _db.CreateCommand();
        command.CommandText = sql; // nosemgrep: csharp.lang.security.sqli.csharp-sqli.csharp-sqli
        return command;
    }

    private void Execute(string sql)
    {
        using var command = Command(sql);
        command.ExecuteNonQuery();
    }
}
