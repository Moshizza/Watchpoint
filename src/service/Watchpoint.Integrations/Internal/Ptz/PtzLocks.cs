using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Integrations.Internal.Ptz;

/// <summary>What became of an operation.</summary>
/// <param name="Taken">Whether the caller got the camera with it: a new holder, for the audit trail.</param>
/// <param name="From">Who lost it to the caller: they are told at once.</param>
/// <param name="Refused">Why it was not done: somebody else has the camera.</param>
/// <param name="FirstRefusal">Whether the caller was refused for the first time since that holder has the camera: the audit trail has one record, not one a try.</param>
internal sealed record PtzOutcome(bool Taken = false, PtzCaller? From = null, Error? Refused = null, bool FirstRefusal = false);

/// <summary>
/// The one lock of each camera (spec VID §7), on the node that runs its connection: whoever moves a camera has it until they have not moved it for the
/// hold time; somebody with a higher priority takes it. A continuous move ends when nothing is heard for <see cref="Silence"/>, whoever fell silent: the
/// client, its connection or its node.
/// </summary>
internal sealed class PtzLocks(TimeProvider time, TimeSpan hold, Action<ConnectionId, DeviceKey, string> stopFailed) : IAsyncDisposable
{
    /// <summary>How long a camera goes on moving without a word.</summary>
    public static readonly TimeSpan Silence = TimeSpan.FromSeconds(1);

    private readonly Dictionary<(ConnectionId Connection, DeviceKey Camera), Lane> _lanes = [];
    private readonly Lock _gate = new();
    private bool _disposed;

    /// <summary>Runs an operation when the caller has the camera, or gets it.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="camera">The camera.</param>
    /// <param name="caller">Who asks.</param>
    /// <param name="operation">The operation.</param>
    /// <param name="move">Runs an operation on the connector; also used for the stop.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The outcome, or what the connector says.</returns>
    public async Task<Result<PtzOutcome>> RunAsync(ConnectionId connection, DeviceKey camera, PtzCaller caller, PtzOperation operation,
        Func<PtzOperation, CancellationToken, Task<Result>> move, CancellationToken ct)
    {
        var lane = Enter((connection, camera));
        try
        {
            await lane.Turn.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var now = time.GetUtcNow();
                var (last, until) = lane.Hold;
                var holder = now < until ? last : null;
                if (holder is not null && holder.Id != caller.Id && caller.Priority <= holder.Priority)
                {
                    return new PtzOutcome(Refused: PtzErrors.LockedError(holder.Name, until), FirstRefusal: lane.Refused.Add(caller.Id));
                }

                if (holder is not null && holder.Source == caller.Source && caller.Number <= holder.Number)
                {
                    // It was overtaken on its way: a move that arrives after the stop must not start the camera again.
                    return new PtzOutcome();
                }

                if (operation is PtzOperation.ContinuousMove continuous)
                {
                    // Set before the camera moves: also when the connector does not say how it went.
                    operation = continuous with { Limit = Silence };
                    lane.StopAfter(Silence, which => StopAsync((connection, camera), lane, which, move));
                }

                var done = await move(operation, ct).ConfigureAwait(false);
                if (operation is PtzOperation.ContinuousMove ? !done.IsSuccess && done.Error.Code.Value == VideoProviderErrors.Unsupported : done.IsSuccess)
                {
                    // It stands, or goes where it was sent and stops there by itself. After any other failure of a move nobody knows.
                    lane.Quiet();
                }

                if (!done.IsSuccess)
                {
                    return done.Error;
                }

                lane.Hold = (caller, now + hold);
                if (holder?.Id == caller.Id)
                {
                    return new PtzOutcome();
                }

                lane.Refused.Clear();
                return new PtzOutcome(Taken: true, From: holder);
            }
            finally
            {
                lane.Turn.Release();
            }
        }
        finally
        {
            Leave();
        }

        Lane Enter((ConnectionId, DeviceKey) key)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!_lanes.TryGetValue(key, out var found))
                {
                    _lanes[key] = found = new Lane(time);
                }

                found.Users++;
                return found;
            }
        }

        void Leave()
        {
            lock (_gate)
            {
                lane.Users--;
                Tidy();
            }
        }
    }

    /// <summary>A source is gone: what it moves stops now, and nothing of it that is still on its way starts the camera again.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="camera">The camera.</param>
    /// <param name="source">The source.</param>
    /// <returns>A task that ends when the camera was told.</returns>
    public async Task EndAsync(ConnectionId connection, DeviceKey camera, Guid source)
    {
        Lane? lane;
        lock (_gate)
        {
            if (!_lanes.TryGetValue((connection, camera), out lane))
            {
                return;
            }

            lane.Users++;
        }

        await lane.Turn.WaitAsync().ConfigureAwait(false);
        Func<Task>? stop = null;
        if (lane.Hold is ({ } last, var until) && last.Source == source)
        {
            lane.Hold = (last with { Number = long.MaxValue }, until);
            stop = lane.StopNow();
        }

        lane.Turn.Release();
        if (stop is not null)
        {
            await stop().ConfigureAwait(false);
        }

        lock (_gate)
        {
            lane.Users--;
            Tidy();
        }
    }

    /// <summary>Who has a camera now.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="camera">The camera.</param>
    /// <returns>The state.</returns>
    public PtzState StateOf(ConnectionId connection, DeviceKey camera)
    {
        lock (_gate)
        {
            return _lanes.TryGetValue((connection, camera), out var lane) ? lane.State : PtzState.Free;
        }
    }

    /// <summary>The holder lets go: the next one need not wait. Whoever does not have the camera changes nothing.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="camera">The camera.</param>
    /// <param name="holder">Who lets go.</param>
    /// <returns>A task that ends when the camera is free.</returns>
    public async Task LetGoAsync(ConnectionId connection, DeviceKey camera, Guid holder)
    {
        Lane? lane;
        lock (_gate)
        {
            if (!_lanes.TryGetValue((connection, camera), out lane))
            {
                return;
            }

            lane.Users++;
        }

        await lane.Turn.WaitAsync().ConfigureAwait(false);
        if (lane.Hold is ({ } last, var until) && last.Id == holder && time.GetUtcNow() is var now && now < until)
        {
            lane.Hold = (last, now);
        }

        lane.Turn.Release();
        lock (_gate)
        {
            lane.Users--;
            Tidy();
        }
    }

    /// <summary>Forgets the cameras of a connection that this node no longer runs: the next node starts without locks.</summary>
    /// <param name="connection">The connection.</param>
    public void Forget(ConnectionId connection)
    {
        lock (_gate)
        {
            foreach (var key in _lanes.Keys.Where(k => k.Connection == connection).ToList())
            {
                _lanes.Remove(key, out var lane);
                lane!.Quiet();
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var lane in _lanes.Values)
            {
                lane.Quiet();
            }

            _lanes.Clear();
        }

        return ValueTask.CompletedTask;
    }

    private async Task StopAsync((ConnectionId Connection, DeviceKey Camera) key, Lane lane, object which, Func<PtzOperation, CancellationToken, Task<Result>> move)
    {
        await lane.Turn.WaitAsync().ConfigureAwait(false);
        try
        {
            // Somebody moved it again while this waited for its turn.
            if (!lane.IsStill(which))
            {
                return;
            }

            lane.Quiet();
            var stopped = await move(new PtzOperation.Stop(), CancellationToken.None).ConfigureAwait(false);
            if (!stopped.IsSuccess)
            {
                stopFailed(key.Connection, key.Camera, stopped.Error.Code.Value);
            }
        }
#pragma warning disable CA1031 // A timer has nobody to tell; the connector has the limit of the move as well.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            stopFailed(key.Connection, key.Camera, ex.GetType().Name);
        }
        finally
        {
            lane.Turn.Release();
        }
    }

    private void Tidy()
    {
        var now = time.GetUtcNow();
        foreach (var old in _lanes.Where(l => l.Value.Users == 0 && !l.Value.IsMoving && now >= l.Value.Hold.Until).Select(l => l.Key).ToList())
        {
            _lanes.Remove(old);
        }
    }

    /// <summary>One camera: its operations run one after the other.</summary>
    private sealed class Lane(TimeProvider time)
    {
        private readonly Lock _gate = new();
        private ITimer? _timer;
        private object? _moving;
        private Func<Task>? _stop;
        private (PtzCaller? Last, DateTimeOffset Until) _hold;

        public SemaphoreSlim Turn { get; } = new(1, 1);

        /// <summary>Gets or sets who moved it last, and until when they have it. Together: it is read without the turn.</summary>
        public (PtzCaller? Last, DateTimeOffset Until) Hold
        {
            get
            {
                lock (_gate)
                {
                    return _hold;
                }
            }

            set
            {
                lock (_gate)
                {
                    _hold = value;
                }
            }
        }

        public PtzState State => Hold is ({ } last, var until) && time.GetUtcNow() < until ? new PtzState(last.Id, last.Name, until) : PtzState.Free;

        /// <summary>Gets who was refused since the holder has the camera.</summary>
        public HashSet<Guid> Refused { get; } = [];

        /// <summary>Gets or sets how many operations are here; changed under the lock of the cameras.</summary>
        public int Users { get; set; }

        public bool IsMoving
        {
            get
            {
                lock (_gate)
                {
                    return _moving is not null;
                }
            }
        }

        /// <summary>Whether it still does this move. Not asked by the clock: a timer may be a little early, and the stop would never come.</summary>
        public bool IsStill(object move)
        {
            lock (_gate)
            {
                return ReferenceEquals(_moving, move);
            }
        }

        public void StopAfter(TimeSpan silence, Func<object, Task> stop)
        {
            lock (_gate)
            {
                _timer?.Dispose();
                var move = new object();
                (_moving, _stop) = (move, () => stop(move));
                _timer = time.CreateTimer(_ => _ = stop(move), null, silence, Timeout.InfiniteTimeSpan);
            }
        }

        /// <summary>The stop of a camera that moves, due now.</summary>
        public Func<Task>? StopNow()
        {
            lock (_gate)
            {
                return _stop;
            }
        }

        public void Quiet()
        {
            lock (_gate)
            {
                _timer?.Dispose();
                (_timer, _moving, _stop) = (null, null, null);
            }
        }
    }
}
