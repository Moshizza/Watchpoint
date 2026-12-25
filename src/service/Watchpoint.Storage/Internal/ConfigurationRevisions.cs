using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Storage.Internal;

/// <summary>
/// Compares the revisions of the configuration every <see cref="ReadInterval"/> and has each module read again what moved (spec STO §7.4). Each part for
/// itself: one that fails or hangs holds up no other, keeps its last good state, and does not count as read.
/// </summary>
internal sealed class ConfigurationRevisions(IServiceProvider services, TimeProvider clock, ILogger<ConfigurationRevisions> logger)
    : BackgroundService, IConfigurationRevisions
{
    /// <summary>How often a node of a cluster looks for changes of the others.</summary>
    public static readonly TimeSpan ReadInterval = TimeSpan.FromSeconds(2);

    /// <summary>A read that takes longer is given up.</summary>
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);

    /// <summary>After this time without a good read a part is reported as behind.</summary>
    public static readonly TimeSpan BehindAfter = TimeSpan.FromSeconds(60);

    private readonly TaskCompletionSource _start = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Late: the modules are built when they are first needed, not when the host lists its services.
    private readonly Lazy<IReadOnlyList<TrackedPart>> _parts = new(() =>
        [.. services.GetServices<IConfigurationPart>().Select(p => new TrackedPart(p)).OrderBy(p => p.Name, StringComparer.Ordinal)]);

    private readonly Lazy<IReadOnlyList<ISelfRevisionedPart>> _own = new(() => [.. services.GetServices<ISelfRevisionedPart>()]);

    private readonly Lazy<IRevisionStore> _store = new(() =>
    {
        var connections = services.GetRequiredService<IStoreConnectionFactory>();
        return connections.GetProvider(StoreKind.Configuration).CreateRevisionStore(connections.GetDatabase(StoreKind.Configuration));
    });

    private long _sequence;
    private bool _unread;

    /// <inheritdoc />
    public IReadOnlyList<string> Behind => _start.Task.IsCompleted && HasOtherNodes
        ? [.. _parts.Value.Where(IsBehind).Select(p => p.Name), .. _own.Value.Where(p => p.IsBehind).Select(p => p.Part)]
        : [];

    /// <inheritdoc />
    public bool HasOtherNodes => services.GetService<IWorkOwnership>() is { IsClustered: true };

    /// <inheritdoc />
    public void Start()
    {
        if (HasOtherNodes)
        {
            foreach (var part in _parts.Value)
            {
                part.Confirm(clock.GetTimestamp());
            }
        }

        _start.TrySetResult();
    }

    /// <inheritdoc />
    public async Task<IPublishRevisions> CatchUpAsync(IReadOnlyCollection<string> parts, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (!HasOtherNodes)
        {
            return Alone.Instance;
        }

        // The touched parts first, in one order: they are held until the publish is over.
        var held = new List<TrackedPart>();
        var own = new List<(ISelfRevisionedPart Part, long Revision, bool Touched)>();
        var publish = new Publish(this, held, own);
        try
        {
            foreach (var part in _own.Value)
            {
                var touched = parts.Contains(part.Part, StringComparer.Ordinal);
                if (await CatchUpAsync(part, ct).ConfigureAwait(false) is { } failure && touched)
                {
                    throw new ConfigurationNotCurrentException(part.Part, failure);
                }

                own.Add((part, part.Revision, touched));
            }

            foreach (var part in _parts.Value.Where(p => parts.Contains(p.Name, StringComparer.Ordinal)))
            {
                if (!await part.EnterAsync(ReadTimeout, clock, ct).ConfigureAwait(false))
                {
                    throw new ConfigurationNotCurrentException(part.Name, part.Failure);
                }

                held.Add(part);
            }

            var read = await CompareAsync(ct).ConfigureAwait(false);
            foreach (var part in held)
            {
                await RefreshAsync(part, read, ct).ConfigureAwait(false);
                if (part.Failure is { } failure)
                {
                    throw new ConfigurationNotCurrentException(part.Name, failure);
                }
            }

            // What the checks read besides: a part that cannot be read stays as it is, and shows in health.
            await Task.WhenAll(_parts.Value.Except(held).Select(async part =>
            {
                if (await part.EnterAsync(ReadTimeout, clock, ct).ConfigureAwait(false))
                {
                    await RefreshAndReleaseAsync(part, read, ct).WaitAsync(ReadTimeout, clock, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            })).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return publish;
        }
        catch
        {
            publish.Dispose();
            throw;
        }
    }

    /// <summary>Compares once and starts to read again what moved.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The reads that were started: the next comparison does not wait for them.</returns>
    public async Task<Task> ReadOnceAsync(CancellationToken ct)
    {
        Comparison read;
        try
        {
            read = await CompareAsync(ct).ConfigureAwait(false);
            _unread = false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (!_unread)
            {
                StorageLog.RevisionsUnread(logger, ex);
            }

            _unread = true;
            Report();
            return Task.CompletedTask;
        }

        // A part that is being read, or held by a publish, has its turn next time.
        var started = _parts.Value.Where(p => p.Gate.Wait(0, CancellationToken.None)).Select(p => RefreshAndReleaseAsync(p, read, ct)).ToList();
        Report();
        return Task.WhenAll(started);
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        base.Dispose();
        if (_parts.IsValueCreated)
        {
            foreach (var part in _parts.Value)
            {
                part.Dispose();
            }
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _start.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
            if (!HasOtherNodes)
            {
                return;
            }

            while (true)
            {
                _ = await ReadOnceAsync(stoppingToken).ConfigureAwait(false);
                await Task.Delay(ReadInterval, clock, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Has a part that counts for itself compare, within the time limit.</summary>
    /// <returns>Why it could not.</returns>
    private async Task<Exception?> CatchUpAsync(ISelfRevisionedPart part, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(ReadTimeout, clock);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            await part.CatchUpAsync(both.Token).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return ex;
        }
    }

    private bool IsBehind(TrackedPart part) => clock.GetElapsedTime(part.Confirmed) > BehindAfter;

    private async Task<Comparison> CompareAsync(CancellationToken ct)
    {
        // The order and the time first: what is written during the read is found the next time.
        var sequence = Interlocked.Increment(ref _sequence);
        var started = clock.GetTimestamp();
        using var timeout = new CancellationTokenSource(ReadTimeout, clock);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        return new Comparison(sequence, started, await _store.Value.ReadAsync(both.Token).ConfigureAwait(false));
    }

    private async Task RefreshAndReleaseAsync(TrackedPart part, Comparison read, CancellationToken ct)
    {
        // Until the module is done, even when it takes no notice of the time limit: two reads of one part never overlap.
        try
        {
            await RefreshAsync(part, read, ct).ConfigureAwait(false);
        }
        finally
        {
            part.Release();
        }
    }

    /// <summary>Has the module read its part again when the revision moved. The caller holds the gate of the part.</summary>
    private async Task RefreshAsync(TrackedPart part, Comparison read, CancellationToken ct)
    {
        if (read.Sequence < part.Sequence)
        {
            return; // Compared with something newer meanwhile.
        }

        part.Sequence = read.Sequence;
        var revision = read.Revisions.GetValueOrDefault(part.Name);
        if (part.Known != revision)
        {
            using var timeout = new CancellationTokenSource(ReadTimeout, clock);
            using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            try
            {
                await part.Reader.ReloadAsync(both.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (part.Failure is null && !ct.IsCancellationRequested)
                {
                    StorageLog.PartUnread(logger, ex, part.Name);
                }

                part.Failure = ex;
                return;
            }

            part.Known = revision;
        }

        part.Failure = null;
        part.Confirm(read.Started);
    }

    /// <summary>Says once when a part is behind, and once when it is not any more.</summary>
    private void Report()
    {
        foreach (var part in _parts.Value)
        {
            var behind = IsBehind(part);
            if (behind && !part.Reported)
            {
                StorageLog.PartBehind(logger, part.Name, BehindAfter.TotalSeconds);
            }
            else if (!behind && part.Reported)
            {
                StorageLog.PartCurrent(logger, part.Name);
            }

            part.Reported = behind;
        }
    }

    private sealed record Comparison(long Sequence, long Started, IReadOnlyDictionary<string, long> Revisions);

    private sealed class TrackedPart(IConfigurationPart reader) : IDisposable
    {
        private long _confirmed;

        public IConfigurationPart Reader => reader;

        public string Name => reader.Part;

        /// <summary>Held while the part is read, and by a publish that touches it.</summary>
        public SemaphoreSlim Gate { get; } = new(1, 1);

        /// <summary>The revision in memory; <see langword="null"/> before the first comparison.</summary>
        public long? Known { get; set; }

        /// <summary>The last comparison (under the gate).</summary>
        public long Sequence { get; set; }

        /// <summary>Why the last read failed.</summary>
        public Exception? Failure { get; set; }

        public bool Reported { get; set; }

        /// <summary>When the part was last known to be what is stored.</summary>
        public long Confirmed => Interlocked.Read(ref _confirmed);

        public void Confirm(long at) => Interlocked.Exchange(ref _confirmed, at);

        /// <summary>Takes the gate, but does not wait longer than the time limit.</summary>
        public async Task<bool> EnterAsync(TimeSpan limit, TimeProvider clock, CancellationToken ct)
        {
            using var timeout = new CancellationTokenSource(limit, clock);
            using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            try
            {
                await Gate.WaitAsync(both.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return false;
            }
        }

        public void Release()
        {
            try
            {
                Gate.Release();
            }
            catch (ObjectDisposedException)
            {
                // The node stopped meanwhile.
            }
        }

        public void Dispose() => Gate.Dispose();
    }

    private sealed class Publish(ConfigurationRevisions owner, List<TrackedPart> held, List<(ISelfRevisionedPart Part, long Revision, bool Touched)> own)
        : IPublishRevisions
    {
        private readonly Dictionary<string, long> _written = new(StringComparer.Ordinal);
        private int _disposed;

        public async Task<bool> AreCurrentAsync(DbConnection connection, DbTransaction transaction, CancellationToken ct)
        {
            // What the publish wrote there keeps the others out by now, and it read what they had written before.
            if (own.Any(p => p.Touched && p.Part.Revision != p.Revision))
            {
                return false;
            }

            if (held.Count == 0)
            {
                return true;
            }

            var revisions = await owner._store.Value.ReadAsync(connection, transaction, ct).ConfigureAwait(false);
            foreach (var part in held)
            {
                var revision = revisions.GetValueOrDefault(part.Name);
                if (revision.Before != part.Known)
                {
                    return false;
                }

                _written[part.Name] = revision.Current;
            }

            return true;
        }

        public async Task<bool> HaveMovedAsync(CancellationToken ct)
        {
            // Any module may have refused for what it did not know of these, touched or not.
            foreach (var (part, revision, _) in own)
            {
                if (await owner.CatchUpAsync(part, ct).ConfigureAwait(false) is null && part.Revision != revision)
                {
                    return true;
                }
            }

            if (held.Count == 0)
            {
                return false;
            }

            var read = await owner.CompareAsync(ct).ConfigureAwait(false);
            return held.Any(p => p.Known != read.Revisions.GetValueOrDefault(p.Name));
        }

        public void InForce(string part)
        {
            if (_written.TryGetValue(part, out var revision))
            {
                held.First(p => p.Name == part).Known = revision;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                held.ForEach(p => p.Release());
            }
        }
    }

    /// <summary>A node on its own is always up to date.</summary>
    private sealed class Alone : IPublishRevisions
    {
        public static readonly Alone Instance = new();

        public Task<bool> AreCurrentAsync(DbConnection connection, DbTransaction transaction, CancellationToken ct) => Task.FromResult(true);

        public Task<bool> HaveMovedAsync(CancellationToken ct) => Task.FromResult(false);

        public void InForce(string part)
        {
        }

        public void Dispose()
        {
        }
    }
}
