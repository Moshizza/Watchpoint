using System.Collections.Concurrent;

namespace Watchpoint.Alarms.Internal.Lifecycle;

/// <summary>Tells who waits for it that this node shows a record another node wrote.</summary>
internal sealed class ShownRecords
{
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _expected = new();

    /// <summary>This node applied a record.</summary>
    /// <param name="id">The record.</param>
    public void Applied(Guid id)
    {
        if (_expected.TryGetValue(id, out var expected))
        {
            expected.TrySetResult();
        }
    }

    /// <summary>Begins to look for records, before they can be written.</summary>
    /// <param name="ids">The records.</param>
    /// <returns>To wait for them; disposed when nobody does any more.</returns>
    public Expectation Expect(IEnumerable<Guid> ids) => new(this, [.. ids]);

    /// <summary>The records somebody waits for.</summary>
    internal sealed class Expectation : IDisposable
    {
        private readonly ShownRecords _owner;
        private readonly Guid[] _ids;
        private readonly TaskCompletionSource[] _applied;

        public Expectation(ShownRecords owner, Guid[] ids)
        {
            _owner = owner;
            _ids = ids;
            _applied = [.. ids.Select(id => owner._expected.GetOrAdd(id, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)))];
        }

        /// <summary>Waits until the records are applied, or the time is up.</summary>
        /// <param name="which">Which of the records, by their index.</param>
        /// <param name="limit">The longest wait.</param>
        /// <param name="time">The clock.</param>
        /// <param name="ct">Cancels waiting.</param>
        /// <returns>A task.</returns>
        public Task WaitAsync(Func<int, bool> which, TimeSpan limit, TimeProvider time, CancellationToken ct) =>
            Task.WhenAny(Task.WhenAll(_applied.Where((_, i) => which(i)).Select(a => a.Task)), Task.Delay(limit, time, ct));

        public void Dispose()
        {
            for (var i = 0; i < _ids.Length; i++)
            {
                _owner._expected.TryRemove(new KeyValuePair<Guid, TaskCompletionSource>(_ids[i], _applied[i]));
            }
        }
    }
}
