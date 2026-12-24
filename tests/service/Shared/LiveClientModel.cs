using System.Diagnostics.CodeAnalysis;
using Watchpoint.Api.Contracts.Live;

namespace Watchpoint.Testing.Live;

/// <summary>
/// What a client shows of one live subscription (spec API §8.4): a snapshot replaces the view and sets the position, a delta
/// at or below the position is ignored. A message can be held on its way in, to let a change happen at that moment.
/// Compiled into the test projects of the modules that own a topic (the shared test library does not reference the API).
/// </summary>
/// <param name="key">The key of an item in the view.</param>
/// <param name="removes">Whether an item leaves the view.</param>
[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Linked into several test projects.")]
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "A hold belongs to the test that asked for it, which disposes it.")]
internal sealed class LiveClientModel(Func<object, string> key, Func<object, bool>? removes = null) : ILiveSink
{
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(30);
    private readonly Lock _lock = new();
    private readonly Dictionary<string, object> _view = new(StringComparer.Ordinal);
    private readonly List<object> _chunks = [];
    private readonly List<int> _deltas = [];
    private long _position;
    private bool _positionFromDelta;
    private int _overtaken;
    private int _snapshots;
    private Hold? _delta;
    private Hold? _snapshot;

    /// <summary>A message held on its way to the client.</summary>
    internal sealed class Hold : IDisposable
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _released = new();

        /// <summary>Completes when the message is held.</summary>
        public Task ReachedAsync() => _reached.Task.WaitAsync(_limit);

        public void Release() => _released.Set();

        public void Dispose() => _released.Dispose();

        internal void Pass()
        {
            _reached.TrySetResult();
            if (!_released.Wait(_limit))
            {
                throw new TimeoutException("The held message was not released.");
            }
        }
    }

    public string SubscriptionId => "s";

    /// <summary>Gets the deltas ignored because a later one was applied before: lost updates.</summary>
    public int Overtaken
    {
        get
        {
            lock (_lock)
            {
                return _overtaken;
            }
        }
    }

    /// <summary>Gets the number of complete snapshots received.</summary>
    public int Snapshots
    {
        get
        {
            lock (_lock)
            {
                return _snapshots;
            }
        }
    }

    /// <summary>Gets the number of items of each delta received.</summary>
    public IReadOnlyList<int> DeltaSizes
    {
        get
        {
            lock (_lock)
            {
                return [.. _deltas];
            }
        }
    }

    /// <summary>Gets what the client shows, by key.</summary>
    public IReadOnlyDictionary<string, object> View
    {
        get
        {
            lock (_lock)
            {
                return new Dictionary<string, object>(_view);
            }
        }
    }

    public T? Shown<T>(string id)
        where T : class
    {
        lock (_lock)
        {
            return _view.GetValueOrDefault(id) as T;
        }
    }

    public Hold HoldNextDelta() => _delta = new Hold();

    public Hold HoldNextSnapshot() => _snapshot = new Hold();

    public void Snapshot(long sequence, IReadOnlyList<object> items, bool last)
    {
        Interlocked.Exchange(ref _snapshot, null)?.Pass();
        lock (_lock)
        {
            _chunks.AddRange(items);
            if (!last)
            {
                return;
            }

            _snapshots++;
            _view.Clear();
            foreach (var item in _chunks)
            {
                _view[key(item)] = item;
            }

            _chunks.Clear();
            _position = sequence;
            _positionFromDelta = false;
        }
    }

    public void Delta(long sequence, object item, string? coalesceKey)
    {
        Interlocked.Exchange(ref _delta, null)?.Pass();
        lock (_lock)
        {
            IReadOnlyList<object> items = item is ILiveDeltaBatch batch ? batch.Items : [item];
            _deltas.Add(items.Count);
            if (sequence <= _position)
            {
                _overtaken += _positionFromDelta ? 1 : 0;
                return;
            }

            _position = sequence;
            _positionFromDelta = true;
            foreach (var one in items)
            {
                if (removes?.Invoke(one) == true)
                {
                    _view.Remove(key(one));
                }
                else
                {
                    _view[key(one)] = one;
                }
            }
        }
    }

    public void Resync(string reason)
    {
        lock (_lock)
        {
            _view.Clear();
            _chunks.Clear();
            _position = 0;
            _positionFromDelta = false;
        }
    }
}
