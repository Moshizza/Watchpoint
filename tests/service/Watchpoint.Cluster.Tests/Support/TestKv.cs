using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Watchpoint.Cluster.Internal.Kv;

namespace Watchpoint.Cluster.Tests.Support;

/// <summary>An in-memory KV bucket with the compare-and-set semantics of JetStream KV (revisions shared by all keys).</summary>
internal sealed class InMemoryKv : IClusterKv
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, KvEntry> _entries = new(StringComparer.Ordinal);
    private readonly List<Channel<KvEntry>> _watchers = [];
    private ulong _revision;

    public string Bucket => "memory";

    /// <summary>Gets or sets a value indicating whether every call fails as if JetStream had no majority.</summary>
    public bool Unavailable { get; set; }

    public IReadOnlyDictionary<string, KvEntry> Entries
    {
        get
        {
            lock (_gate)
            {
                return new Dictionary<string, KvEntry>(_entries, StringComparer.Ordinal);
            }
        }
    }

    public ValueTask<KvEntry?> GetAsync(string key, CancellationToken ct)
    {
        Check();
        lock (_gate)
        {
            return ValueTask.FromResult(_entries.GetValueOrDefault(key));
        }
    }

    public ValueTask<ulong> CreateAsync(string key, ReadOnlyMemory<byte> value, CancellationToken ct)
    {
        Check();
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var e) && !e.Deleted)
            {
                throw new KvConflictException("exists");
            }

            return ValueTask.FromResult(Write(key, value, deleted: false));
        }
    }

    public ValueTask<ulong> UpdateAsync(string key, ReadOnlyMemory<byte> value, ulong expectedRevision, CancellationToken ct)
    {
        Check();
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var e) || e.Revision != expectedRevision)
            {
                throw new KvConflictException("wrong last revision");
            }

            return ValueTask.FromResult(Write(key, value, deleted: false));
        }
    }

    public ValueTask DeleteAsync(string key, ulong expectedRevision, CancellationToken ct)
    {
        Check();
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var e) || e.Revision != expectedRevision)
            {
                throw new KvConflictException("wrong last revision");
            }

            Write(key, ReadOnlyMemory<byte>.Empty, deleted: true);
            return ValueTask.CompletedTask;
        }
    }

    public ValueTask<ulong> PutAsync(string key, ReadOnlyMemory<byte> value, CancellationToken ct)
    {
        Check();
        lock (_gate)
        {
            return ValueTask.FromResult(Write(key, value, deleted: false));
        }
    }

    public async IAsyncEnumerable<KvEntry> WatchAsync(string filter, [EnumeratorCancellation] CancellationToken ct)
    {
        Check();
        var channel = Channel.CreateUnbounded<KvEntry>();
        lock (_gate)
        {
            foreach (var entry in _entries.Values.Where(e => !e.Deleted).OrderBy(e => e.Revision))
            {
                channel.Writer.TryWrite(entry);
            }

            _watchers.Add(channel);
        }

        try
        {
            var prefix = filter.EndsWith('>') ? filter[..^1] : filter;
            await foreach (var entry in channel.Reader.ReadAllAsync(ct))
            {
                if (filter == ">" || entry.Key.StartsWith(prefix, StringComparison.Ordinal) || entry.Key == filter)
                {
                    yield return entry;
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                _watchers.Remove(channel);
            }
        }
    }

    private ulong Write(string key, ReadOnlyMemory<byte> value, bool deleted)
    {
        var entry = new KvEntry(key, value.ToArray(), ++_revision, deleted);
        _entries[key] = entry;
        foreach (var watcher in _watchers)
        {
            watcher.Writer.TryWrite(entry);
        }

        return entry.Revision;
    }

    private void Check()
    {
        if (Unavailable)
        {
            throw new KvUnavailableException("no JetStream majority (test)");
        }
    }
}

/// <summary>A KV bucket that can be made unavailable, in front of a real one.</summary>
internal sealed class SwitchableKv(IClusterKv inner) : IClusterKv
{
    public bool Unavailable { get; set; }

    /// <summary>Gets or sets a value indicating whether a put waits for its cancellation instead of answering (an isolated server).</summary>
    public bool Hang { get; set; }

    public string Bucket => inner.Bucket;

    public ValueTask<KvEntry?> GetAsync(string key, CancellationToken ct) => Check() ?? inner.GetAsync(key, ct);

    public ValueTask<ulong> CreateAsync(string key, ReadOnlyMemory<byte> value, CancellationToken ct) => Fail<ulong>() ?? inner.CreateAsync(key, value, ct);

    public ValueTask<ulong> UpdateAsync(string key, ReadOnlyMemory<byte> value, ulong expectedRevision, CancellationToken ct) =>
        Fail<ulong>() ?? inner.UpdateAsync(key, value, expectedRevision, ct);

    public ValueTask DeleteAsync(string key, ulong expectedRevision, CancellationToken ct) =>
        Unavailable ? throw new KvUnavailableException("test") : inner.DeleteAsync(key, expectedRevision, ct);

    public ValueTask<ulong> PutAsync(string key, ReadOnlyMemory<byte> value, CancellationToken ct) =>
        Hang ? HangAsync(ct) : Fail<ulong>() ?? inner.PutAsync(key, value, ct);

    private static async ValueTask<ulong> HangAsync(CancellationToken ct)
    {
        // Never answers: completes only when the caller gives up.
        var never = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = ct.Register(() => never.TrySetCanceled(ct));
        return await never.Task.ConfigureAwait(false);
    }

    public IAsyncEnumerable<KvEntry> WatchAsync(string filter, CancellationToken ct) => inner.WatchAsync(filter, ct);

    private ValueTask<KvEntry?>? Check() => Unavailable ? throw new KvUnavailableException("test") : null;

    private ValueTask<T>? Fail<T>() => Unavailable ? throw new KvUnavailableException("test") : null;
}
