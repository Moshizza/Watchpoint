using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal.Log;

namespace Watchpoint.Pipeline.Internal.Nats;

/// <summary>
/// Creates or updates the streams of the event log at start-up (spec PIP §5.1; run by the host in phase
/// <c>Infrastructure</c>, order 20), idempotently:
/// <list type="bullet">
/// <item>missing streams are created, with sizes that are planned together before the first one is made;</item>
/// <item>a stream whose settings drifted (age, size, duplicate window, message size, replicas, direct access, discard
/// policy) is updated;</item>
/// <item>a stream that differs in a setting JetStream cannot change (subjects are never changed by this node; storage
/// type, retention policy, delete and purge protection) stops the start-up with <c>pipeline.stream.incompatible</c>;</item>
/// <item>a refusal because of the name says nothing about the settings: the stream is read until it can be read, or made when it is gone;</item>
/// <item>a cluster that cannot yet place a stream on its replicas is waited for (<c>PlacementTimeout</c>), then
/// start-up stops with <c>pipeline.stream.too_few_peers</c>;</item>
/// <item>JetStream reserves the maximum size of a stream: when it has less storage, smaller sizes are planned (never below the current size of
/// an existing stream) and a warning is logged; without room for the smallest ones nothing is made (<c>pipeline.stream.no_room</c>);</item>
/// <item>in a cluster, the streams are made only when the servers have reported the reservations of what was there before.</item>
/// </list>
/// </summary>
internal sealed class StreamProvisioner(
    ILogBroker broker, PipelineOptions options, TimeProvider timeProvider, ILogger<StreamProvisioner> logger, IEventLogServers? servers = null) : IEventLogSetup
{
    /// <summary>
    /// The servers of a cluster report what they have reserved at most once a second. A stream placed before that report counts as if
    /// there were still room, and what is reserved too much stays: no size fits any more, and JetStream refuses to shrink the others.
    /// </summary>
    private static readonly TimeSpan _reservationReport = TimeSpan.FromSeconds(2);

    /// <summary>How long a node that makes the streams is waited for: it needs seconds. After that it is taken for stopped.</summary>
    private static readonly TimeSpan _turnLimit = TimeSpan.FromSeconds(30);

    /// <summary>A stream without a limit reserves nothing.</summary>
    private const long NoLimit = -1;

    private readonly LogNaming _naming = new(options);
    private volatile bool _ready;

    /// <summary>Gets a value indicating whether the streams were found or created since start-up.</summary>
    public bool Ready => _ready;

    /// <summary>Gets why the last attempt to prepare the streams failed.</summary>
    public Error? Problem { get; private set; }

    /// <summary>
    /// The stream settings the configuration asks for. The small global streams come first: when JetStream is short
    /// of storage it is the size of <c>WP_LOG</c> that gives way.
    /// </summary>
    public IReadOnlyList<StreamSettings> DesiredStreams() =>
    [
        Desired(LogStream.Cfg, options.GlobalRetention, options.GlobalMaxBytes),
        Desired(LogStream.Sys, options.GlobalRetention, options.GlobalMaxBytes),
        // A run can carry what its trigger said about a person: it goes when the trigger's own record goes (HIS §12).
        Desired(LogStream.Aut, options.Retention, Math.Min(options.GlobalMaxBytes, PipelineOptions.AutomationMaxBytes)),
        Desired(LogStream.Log, options.Retention, options.MaxBytes),
    ];

    public async Task EnsureStreamsAsync(CancellationToken ct)
    {
        try
        {
            await EnsureAsync(ct).ConfigureAwait(false);
            Problem = null;
        }
        catch (PipelineException ex)
        {
            Problem = ex.Error;
            throw;
        }
    }

    private async Task EnsureAsync(CancellationToken ct)
    {
        var desired = DesiredStreams();
        var wait = new PlacementWait(options, timeProvider, logger);
        var there = await ReadAsync(desired, ct).ConfigureAwait(false);
        if (there.Count < desired.Count)
        {
            there = await MakeMissingAsync(desired, desired.First(s => !there.ContainsKey(s.Name)), wait, ct).ConfigureAwait(false);
            if (there.Count > 0 && there.Values.Any(s => s.Replicas > 1))
            {
                // This node or another one just made some: before the others grow, the servers must have said so.
                await Task.Delay(_reservationReport, timeProvider, ct).ConfigureAwait(false);
            }
        }

        // The missing ones came first: what is there may grow into what they left.
        foreach (var stream in desired)
        {
            if (there.TryGetValue(stream.Name, out var existing))
            {
                await PlacedAsync(stream, token => UpdateAsync(stream, existing, there, token), wait, ct).ConfigureAwait(false);
            }
        }

        _ready = true;
        var names = string.Join(", ", desired.Select(s => s.Name));
        PipelineLog.StreamsReady(logger, names);
    }

    /// <summary>
    /// Makes all streams that are missing. JetStream does not say how much room it has, it only refuses a size. So one empty stream first
    /// reserves the sum of all, smaller until it fits, and the real ones are made with what was planned for them. One node at a time: a second
    /// one that starts now waits, and finds the streams.
    /// </summary>
    /// <returns>The streams that were there before.</returns>
    private async ValueTask<IReadOnlyDictionary<string, StreamSettings>> MakeMissingAsync(IReadOnlyList<StreamSettings> desired, StreamSettings first, PlacementWait wait, CancellationToken ct)
    {
        var turn = Temporary(_naming.SetupStream, _naming.SetupSubject(Guid.NewGuid()), NoLimit) with { Replicas = await CopiesAsync(desired[0], ct).ConfigureAwait(false) };
        if (await TakeTurnAsync(turn, desired, first, wait, ct).ConfigureAwait(false) is { } made)
        {
            return made;
        }

        try
        {
            var cluster = turn.Replicas > 1;
            var left = await RetryAsync(token => broker.GetStreamAsync(_naming.RoomStream, token), ct).ConfigureAwait(false) is not null;
            if (left)
            {
                await DeleteAsync(_naming.RoomStream, ct).ConfigureAwait(false);
            }

            var there = await ReadAsync(desired, ct).ConfigureAwait(false);
            var missing = desired.Where(s => !there.ContainsKey(s.Name)).ToList();
            if (missing.Count == 0)
            {
                return there;
            }

            if (cluster && (left || there.Count > 0))
            {
                // Another node may have made one a moment ago.
                await Task.Delay(_reservationReport, timeProvider, ct).ConfigureAwait(false);
            }

            var planned = await PlanAsync(missing, turn.Replicas, wait, ct).ConfigureAwait(false);
            if (cluster)
            {
                await Task.Delay(_reservationReport, timeProvider, ct).ConfigureAwait(false);
            }

            foreach (var (stream, bytes) in missing.Zip(planned))
            {
                var copies = await CopiesAsync(stream, ct).ConfigureAwait(false);
                await PlacedAsync(stream, token => CreateAsync(stream with { MaxBytes = bytes, Replicas = copies }, token), wait, ct).ConfigureAwait(false);
                if (bytes != stream.MaxBytes)
                {
                    PipelineLog.StreamReduced(logger, stream.Name, bytes, stream.MaxBytes);
                }
            }

            return there;
        }
        finally
        {
            await LeaveAsync(turn).ConfigureAwait(false);
        }
    }

    /// <summary>Waits until no other node makes the streams. One that stopped while it did is not waited for longer than <see cref="_turnLimit"/>.</summary>
    /// <param name="turn">The empty stream that says whose turn it is.</param>
    /// <param name="desired">All streams.</param>
    /// <param name="first">The first stream to make: errors name it.</param>
    /// <param name="wait">The wait for a cluster that is still forming.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns><see langword="null"/> when it is the turn of this node; the streams when another one made them meanwhile.</returns>
    private async ValueTask<IReadOnlyDictionary<string, StreamSettings>?> TakeTurnAsync(
        StreamSettings turn, IReadOnlyList<StreamSettings> desired, StreamSettings first, PlacementWait wait, CancellationToken ct)
    {
        string? holder = null;
        var since = timeProvider.GetTimestamp();
        var refused = 0;
        var waited = false;
        while (true)
        {
            string? now;
            try
            {
                StreamSettings? existing = null;
                await PlacedAsync(first, async token => existing = await CreateOrFindAsync(turn, token).ConfigureAwait(false), wait, ct).ConfigureAwait(false);
                now = existing?.Subjects[0];
                if (existing is null)
                {
                    if (!waited)
                    {
                        return null;
                    }

                    // Several nodes may have waited for the same one that stopped: the deletion of another one can still be on its way, and hit
                    // this stream instead. Who is still there after a moment has the turn.
                    await Task.Delay(_reservationReport, timeProvider, ct).ConfigureAwait(false);
                    if (await HolderAsync(ct).ConfigureAwait(false) == turn.Subjects[0])
                    {
                        return null;
                    }
                }
            }
            catch (BrokerRejectedException ex)
            {
                throw new PipelineException(PipelineErrors.StreamIncompatible(first.Name, ex.Message), ex);
            }
            catch (BrokerStorageException ex)
            {
                // A full server takes not even a stream that reserves nothing, and it says that before it says that there is one already.
                now = await HolderAsync(ct).ConfigureAwait(false);
                if (now is null)
                {
                    var there = await ReadAsync(desired, ct).ConfigureAwait(false);
                    if (there.Count == desired.Count)
                    {
                        return there;
                    }

                    // It is gone just now, it cannot be read yet, or the refusal had nothing to do with it.
                    if (++refused >= 3)
                    {
                        var missing = desired.Where(s => !there.ContainsKey(s.Name)).ToList();
                        throw new PipelineException(PipelineErrors.StreamsNoRoom(missing.Sum(s => Math.Min(s.MaxBytes, options.MinStreamBytes)), missing.Count, ex.Message), ex);
                    }

                    if (refused > 1)
                    {
                        // Still nobody plans: what holds the room is left from a node that stopped.
                        await DeleteAsync(_naming.RoomStream, ct).ConfigureAwait(false);
                    }

                    await Task.Delay(_reservationReport, timeProvider, ct).ConfigureAwait(false);
                    continue;
                }
            }

            if (now is not null)
            {
                waited = true;
                if (now != holder)
                {
                    (holder, since) = (now, timeProvider.GetTimestamp());
                }
                else if (timeProvider.GetElapsedTime(since) >= _turnLimit)
                {
                    // Read a moment ago: only what was seen all the time goes.
                    await DeleteAsync(turn.Name, ct).ConfigureAwait(false);
                    continue;
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(1), timeProvider, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Whose turn it is: the subject of the empty stream.</summary>
    private async ValueTask<string?> HolderAsync(CancellationToken ct) =>
        (await RetryAsync(token => broker.GetStreamAsync(_naming.SetupStream, token), ct).ConfigureAwait(false))?.Subjects is [var subject, ..] ? subject : null;

    /// <summary>The largest sizes that fit together, in the order of <paramref name="missing"/>.</summary>
    private async ValueTask<IReadOnlyList<long>> PlanAsync(List<StreamSettings> missing, int copies, PlacementWait wait, CancellationToken ct)
    {
        BrokerStorageException? refusal = null;
        IReadOnlyList<long> smallest = [];
        foreach (var plan in StreamSizes.Plans([.. missing.Select(s => s.MaxBytes)], options.MinStreamBytes))
        {
            smallest = plan;
            var room = Temporary(_naming.RoomStream, _naming.RoomSubject, plan.Aggregate(0L, (sum, bytes) => sum > long.MaxValue - bytes ? long.MaxValue : sum + bytes)) with { Replicas = copies };
            try
            {
                await PlacedAsync(missing[0], async token =>
                {
                    if (await CreateOrFindAsync(room, token).ConfigureAwait(false) is not null)
                    {
                        // Left from a node that stopped: it is this node's turn.
                        await broker.DeleteStreamAsync(room.Name, token).ConfigureAwait(false);
                        throw new BrokerUnavailableException("The room of another node was in the way.");
                    }
                }, wait, ct).ConfigureAwait(false);
            }
            catch (BrokerStorageException ex)
            {
                refusal = ex;
                continue;
            }
            catch (BrokerRejectedException ex)
            {
                throw new PipelineException(PipelineErrors.StreamIncompatible(missing[0].Name, ex.Message), ex);
            }

            await DeleteAsync(room.Name, ct).ConfigureAwait(false);
            return plan;
        }

        throw new PipelineException(PipelineErrors.StreamsNoRoom(smallest.Sum(), missing.Count, refusal?.Message ?? string.Empty), refusal);
    }

    private async ValueTask CreateAsync(StreamSettings stream, CancellationToken ct)
    {
        try
        {
            // One that is there was made by a node that did not wait for its turn (one of an older version).
            if (await CreateOrFindAsync(stream, ct).ConfigureAwait(false) is { } existing && ImmutableDifferences(stream, existing) is { Count: > 0 } differences)
            {
                throw new PipelineException(PipelineErrors.StreamIncompatible(stream.Name, string.Join("; ", differences)));
            }
        }
        catch (BrokerStorageException ex)
        {
            throw new PipelineException(PipelineErrors.StreamsNoRoom(stream.MaxBytes, 1, ex.Message), ex);
        }
        catch (BrokerRejectedException ex)
        {
            throw new PipelineException(PipelineErrors.StreamIncompatible(stream.Name, ex.Message), ex);
        }
    }

    /// <summary>
    /// Creates a stream, or gives the one that has its name. One that cannot be read yet, or is gone just now, is no answer: like a server that is
    /// away, <see cref="BrokerRetry"/> asks again.
    /// </summary>
    private async ValueTask<StreamSettings?> CreateOrFindAsync(StreamSettings stream, CancellationToken ct)
    {
        try
        {
            await broker.CreateStreamAsync(stream, ct).ConfigureAwait(false);
            return null;
        }
        catch (BrokerNameInUseException ex)
        {
            return await broker.GetStreamAsync(stream.Name, ct).ConfigureAwait(false) ?? throw new BrokerUnavailableException(ex.Message, ex);
        }
    }

    private async ValueTask DeleteAsync(string stream, CancellationToken ct) =>
        await RetryAsync(async token =>
        {
            await broker.DeleteStreamAsync(stream, token).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);

    /// <summary>Best effort, also when the start was cancelled: what stays is taken away by the next start.</summary>
    private async ValueTask LeaveAsync(StreamSettings turn)
    {
        using var limit = new CancellationTokenSource(options.OperationTimeout, timeProvider);
        try
        {
            // Another node that took this one for stopped has its own there now.
            if ((await broker.GetStreamAsync(turn.Name, limit.Token).ConfigureAwait(false))?.Subjects is [var subject, ..] && subject == turn.Subjects[0])
            {
                await broker.DeleteStreamAsync(_naming.RoomStream, limit.Token).ConfigureAwait(false);
                await broker.DeleteStreamAsync(turn.Name, limit.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is BrokerUnavailableException or BrokerRejectedException or OperationCanceledException)
        {
            PipelineLog.SetupStreamStays(logger, ex, turn.Name);
        }
    }

    private async ValueTask<IReadOnlyDictionary<string, StreamSettings>> ReadAsync(IReadOnlyList<StreamSettings> desired, CancellationToken ct)
    {
        var there = new Dictionary<string, StreamSettings>(StringComparer.Ordinal);
        foreach (var stream in desired)
        {
            if (await RetryAsync(token => broker.GetStreamAsync(stream.Name, token), ct).ConfigureAwait(false) is { } existing)
            {
                var incompatible = ImmutableDifferences(stream, existing);
                if (incompatible.Count > 0)
                {
                    throw new PipelineException(PipelineErrors.StreamIncompatible(stream.Name, string.Join("; ", incompatible)));
                }

                there[stream.Name] = existing;
            }
        }

        return there;
    }

    /// <summary>The first failure is logged with its reason (1602), and the end of the wait (1687): a start that takes long must not look like one that hangs.</summary>
    private async ValueTask<T> RetryAsync<T>(Func<CancellationToken, ValueTask<T>> operation, CancellationToken ct)
    {
        var started = timeProvider.GetTimestamp();
        var attempts = 0;
        var result = await BrokerRetry.RunAsync(token =>
        {
            attempts++;
            return operation(token);
        }, options, timeProvider, logger, ct).ConfigureAwait(false);
        if (attempts > 1)
        {
            var waited = (long)timeProvider.GetElapsedTime(started).TotalMilliseconds;
            PipelineLog.SetupGoesOn(logger, waited);
        }

        return result;
    }

    /// <summary>Runs a creation or an update, and again while the cluster is still forming.</summary>
    private async ValueTask PlacedAsync(StreamSettings stream, Func<CancellationToken, ValueTask> operation, PlacementWait wait, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await RetryAsync(async token =>
                {
                    await operation(token).ConfigureAwait(false);
                    return true;
                }, ct).ConfigureAwait(false);
                return;
            }
            catch (BrokerPlacementException ex)
            {
                await wait.DelayAsync(stream, ex, ct).ConfigureAwait(false);
            }
        }
    }

    private static List<string> ImmutableDifferences(StreamSettings desired, StreamSettings existing)
    {
        var differences = new List<string>();
        if (!desired.Subjects.ToHashSet(StringComparer.Ordinal).SetEquals(existing.Subjects))
        {
            differences.Add($"subjects are [{string.Join(", ", existing.Subjects)}], expected [{string.Join(", ", desired.Subjects)}]");
        }

        if (!existing.FileStorage)
        {
            differences.Add("storage is not file");
        }

        if (!existing.LimitsRetention)
        {
            differences.Add("retention policy is not limits");
        }

        if (!existing.DenyDelete)
        {
            differences.Add("message deletion is allowed");
        }

        if (!existing.DenyPurge)
        {
            differences.Add("purge is allowed");
        }

        return differences;
    }

    private static List<string> Drift(StreamSettings desired, StreamSettings existing)
    {
        var changes = new List<string>();
        if (desired.MaxAge != existing.MaxAge)
        {
            changes.Add($"max age {existing.MaxAge} -> {desired.MaxAge}");
        }

        if (desired.MaxBytes != existing.MaxBytes)
        {
            changes.Add($"max bytes {existing.MaxBytes} -> {desired.MaxBytes}");
        }

        if (desired.DuplicateWindow != existing.DuplicateWindow)
        {
            changes.Add($"duplicate window {existing.DuplicateWindow} -> {desired.DuplicateWindow}");
        }

        if (desired.MaxMessageSize != existing.MaxMessageSize)
        {
            changes.Add($"max message size {existing.MaxMessageSize} -> {desired.MaxMessageSize}");
        }

        if (desired.Replicas != existing.Replicas)
        {
            changes.Add($"replicas {existing.Replicas} -> {desired.Replicas}");
        }

        if (!existing.AllowDirect)
        {
            changes.Add("direct access enabled");
        }

        if (!existing.DiscardOld)
        {
            changes.Add("discard policy -> old");
        }

        return changes;
    }

    private StreamSettings Desired(LogStream stream, TimeSpan maxAge, long maxBytes) => new()
    {
        Name = _naming.StreamName(stream),
        Subjects = [_naming.StreamSubjects(stream)],
        MaxAge = maxAge,
        MaxBytes = maxBytes,
        DuplicateWindow = options.DuplicateWindow,
        MaxMessageSize = options.MaxMessageSize,
        Replicas = options.Replicas,
    };

    /// <summary>With a cluster that grows by itself, no more copies than it has servers for; they are raised when the servers are there (CLU §4.4).</summary>
    private async ValueTask<int> CopiesAsync(StreamSettings stream, CancellationToken ct, int existing = 0) =>
        servers is not null && await servers.CountAsync(ct).ConfigureAwait(false) is { } count
            ? EventLogCopies.For(options.ReplicasSet ? options.Replicas : null, count, existing)
            : stream.Replicas;

    private StreamSettings Temporary(string name, string subject, long bytes) => new()
    {
        Name = name,
        Subjects = [subject],
        MaxAge = options.GlobalRetention,
        MaxBytes = bytes,
        DuplicateWindow = options.DuplicateWindow,
        MaxMessageSize = options.MaxMessageSize,
        Replicas = options.Replicas,
    };

    private async ValueTask UpdateAsync(StreamSettings desired, StreamSettings existing, IReadOnlyDictionary<string, StreamSettings> there, CancellationToken ct)
    {
        desired = desired with { Replicas = await CopiesAsync(desired, ct, existing.Replicas).ConfigureAwait(false) };
        if (Drift(desired, existing).Count == 0)
        {
            return;
        }

        var applied = await UpdateFittingAsync(desired, existing, there, ct).ConfigureAwait(false);
        var changes = Drift(applied, existing);
        if (changes.Count > 0)
        {
            var summary = string.Join("; ", changes);
            PipelineLog.StreamUpdated(logger, desired.Name, summary);
        }
    }

    /// <summary>Updates the stream with the largest size JetStream can reserve, never below the size it has.</summary>
    private async ValueTask<StreamSettings> UpdateFittingAsync(StreamSettings desired, StreamSettings existing, IReadOnlyDictionary<string, StreamSettings> there, CancellationToken ct)
    {
        var candidate = desired;
        while (true)
        {
            try
            {
                if (Drift(candidate, existing).Count > 0)
                {
                    await broker.UpdateStreamAsync(candidate, ct).ConfigureAwait(false);
                }

                if (candidate.MaxBytes != desired.MaxBytes)
                {
                    PipelineLog.StreamReduced(logger, desired.Name, candidate.MaxBytes, desired.MaxBytes);
                }

                return candidate;
            }
            catch (BrokerStorageException ex)
            {
                var floor = Math.Max(options.MinStreamBytes, existing.MaxBytes);
                if (candidate.MaxBytes <= floor)
                {
                    // More copies than before, and a server without room for one: it needs room for all streams, not only for this one.
                    throw new PipelineException(PipelineErrors.StreamsNoRoom(there.Values.Sum(s => s.MaxBytes), there.Count, ex.Message), ex);
                }

                candidate = candidate with { MaxBytes = Math.Max(candidate.MaxBytes / 2, floor) };
            }
            catch (BrokerRejectedException ex)
            {
                throw new PipelineException(PipelineErrors.StreamIncompatible(desired.Name, ex.Message), ex);
            }
        }
    }

    /// <summary>
    /// The wait for a cluster that is still forming: one budget of <c>PlacementTimeout</c> for all streams, counted from
    /// the first refusal, with a growing delay.
    /// </summary>
    private sealed class PlacementWait(PipelineOptions options, TimeProvider timeProvider, ILogger logger)
    {
        private static readonly TimeSpan _logInterval = TimeSpan.FromSeconds(5);
        private TimeSpan _delay = options.RetryDelayMin;
        private long? _since;
        private long? _lastLog;

        /// <summary>Waits before the next attempt, or fails with <c>pipeline.stream.too_few_peers</c>.</summary>
        public async ValueTask DelayAsync(StreamSettings stream, BrokerPlacementException refusal, CancellationToken ct)
        {
            var now = timeProvider.GetTimestamp();
            _since ??= now;
            var left = options.PlacementTimeout - timeProvider.GetElapsedTime(_since.Value, now);
            if (left <= TimeSpan.Zero)
            {
                throw new PipelineException(PipelineErrors.StreamTooFewPeers(stream.Name, stream.Replicas, refusal.Message), refusal);
            }

            if (_lastLog is null || timeProvider.GetElapsedTime(_lastLog.Value, now) >= _logInterval)
            {
                _lastLog = now;
                PipelineLog.WaitingForPeers(logger, stream.Name, stream.Replicas, refusal.Message, left);
            }

            await Task.Delay(_delay < left ? _delay : left, timeProvider, ct).ConfigureAwait(false);
            _delay = BrokerRetry.Next(_delay, options.PlacementRetryDelayMax);
        }
    }
}
