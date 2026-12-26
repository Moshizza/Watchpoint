using System.Collections.Concurrent;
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
    private const int MaxConflicts = 500;
    private readonly ConcurrentDictionary<string, KvEntry> _inFlight = new(StringComparer.Ordinal);
    private int _conflicts;
    private bool _isolatedLeader;

    public bool Unavailable { get; set; }

    /// <summary>Gets or sets a value indicating whether a put waits for its cancellation instead of answering (an isolated server).</summary>
    public bool Hang { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this node's server is the stream leader and is cut from the majority. As measured
    /// on nats-server 2.15.2 it proposes a compare-and-set with the right revision without ever acknowledging it, then answers
    /// "wrong last revision" to the next ones. Healing drops what it proposed.
    /// </summary>
    public bool IsolatedLeader
    {
        get => _isolatedLeader;
        set
        {
            _isolatedLeader = value;
            _inFlight.Clear();
        }
    }

    /// <summary>Gets or sets a value indicating whether an isolated leader also reads back what it proposed (worst case, not observed).</summary>
    public bool ReadsUncommitted { get; set; }

    /// <summary>Gets or sets a value indicating whether another node always creates the key first (a healthy, committed conflict).</summary>
    public bool LosesCreates { get; set; }

    /// <summary>Gets or sets what happens when an update is sent and again when its answer arrives (time passing on the way).</summary>
    public Action? OnUpdate { get; set; }

    /// <summary>Gets the number of conflicts this double answered itself.</summary>
    public int Conflicts => Volatile.Read(ref _conflicts);

    /// <summary>Gets or sets what the answer of an update waits for once the update is stored; <see langword="null"/> for nothing.</summary>
    public Func<string, Task?>? AnswersAfter { get; set; }

    /// <summary>Gets or sets what a replica that is behind answers to a read; <see langword="null"/> for the current entry.</summary>
    public Func<string, KvEntry?>? BehindBy { get; set; }

    public string Bucket => inner.Bucket;

    public ValueTask<KvEntry?> GetAsync(string key, CancellationToken ct)
    {
        Fail();
        if (BehindBy?.Invoke(key) is { } old)
        {
            return new(old);
        }

        return IsolatedLeader && ReadsUncommitted && _inFlight.TryGetValue(key, out var proposed) ? new(proposed) : inner.GetAsync(key, ct);
    }

    public async ValueTask<ulong> CreateAsync(string key, ReadOnlyMemory<byte> value, CancellationToken ct)
    {
        Fail();
        if (LosesCreates)
        {
            Interlocked.Increment(ref _conflicts);
            throw new KvConflictException("created by another node (test)");
        }

        if (IsolatedLeader)
        {
            var stored = await inner.GetAsync(key, ct).ConfigureAwait(false);
            throw Propose(key, value, stored is null || stored.Deleted, stored?.Revision ?? 0, deleted: false);
        }

        return await inner.CreateAsync(key, value, ct).ConfigureAwait(false);
    }

    public async ValueTask<ulong> UpdateAsync(string key, ReadOnlyMemory<byte> value, ulong expectedRevision, CancellationToken ct)
    {
        OnUpdate?.Invoke();
        try
        {
            var revision = await SendUpdateAsync(key, value, expectedRevision, ct).ConfigureAwait(false);
            if (AnswersAfter?.Invoke(key) is { } wait)
            {
                await wait.WaitAsync(ct).ConfigureAwait(false);
            }

            return revision;
        }
        finally
        {
            OnUpdate?.Invoke();
        }
    }

    private async ValueTask<ulong> SendUpdateAsync(string key, ReadOnlyMemory<byte> value, ulong expectedRevision, CancellationToken ct)
    {
        Fail();
        if (IsolatedLeader)
        {
            var stored = await inner.GetAsync(key, ct).ConfigureAwait(false);
            throw Propose(key, value, stored?.Revision == expectedRevision, expectedRevision, deleted: false);
        }

        return await inner.UpdateAsync(key, value, expectedRevision, ct).ConfigureAwait(false);
    }

    public async ValueTask DeleteAsync(string key, ulong expectedRevision, CancellationToken ct)
    {
        Fail();
        if (IsolatedLeader)
        {
            var stored = await inner.GetAsync(key, ct).ConfigureAwait(false);
            throw Propose(key, ReadOnlyMemory<byte>.Empty, stored?.Revision == expectedRevision, expectedRevision, deleted: true);
        }

        await inner.DeleteAsync(key, expectedRevision, ct).ConfigureAwait(false);
    }

    public ValueTask<ulong> PutAsync(string key, ReadOnlyMemory<byte> value, CancellationToken ct)
    {
        if (Hang)
        {
            return HangAsync(ct);
        }

        Fail();
        return inner.PutAsync(key, value, ct);
    }

    public IAsyncEnumerable<KvEntry> WatchAsync(string filter, CancellationToken ct) => inner.WatchAsync(filter, ct);

    private static async ValueTask<ulong> HangAsync(CancellationToken ct)
    {
        // Never answers: completes only when the caller gives up.
        var never = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = ct.Register(() => never.TrySetCanceled(ct));
        return await never.Task.ConfigureAwait(false);
    }

    private void Fail()
    {
        if (Unavailable)
        {
            throw new KvUnavailableException("test");
        }
    }

    /// <summary>What an isolated leader answers to a compare-and-set: nothing when it could propose it, else a conflict.</summary>
    private Exception Propose(string key, ReadOnlyMemory<byte> value, bool expected, ulong revision, bool deleted)
    {
        if (expected && _inFlight.TryAdd(key, new KvEntry(key, value.ToArray(), revision + 1, deleted)))
        {
            return new KvUnavailableException("proposed, never acknowledged (test)");
        }

        // A caller that retries without end fails here instead of overflowing the stack.
        return Interlocked.Increment(ref _conflicts) > MaxConflicts
            ? new InvalidOperationException("endless retry against an isolated leader (test)")
            : new KvConflictException("wrong last revision (isolated leader, test)");
    }
}
