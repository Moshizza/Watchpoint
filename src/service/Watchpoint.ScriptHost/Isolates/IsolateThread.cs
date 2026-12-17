using System.Collections.Concurrent;

namespace Watchpoint.ScriptHost.Isolates;

/// <summary>
/// The one thread an isolate runs on (SCR §5: async handlers interleave on one thread per isolate). Work items run in order;
/// an item's exception is passed to the error callback and never stops the thread.
/// </summary>
internal sealed class IsolateThread : IDisposable
{
    private readonly BlockingCollection<Action> _work = [];
    private readonly Thread _thread;
    private readonly Action<Exception> _error;
    private volatile bool _closed;

    public IsolateThread(string name, Action<Exception> error)
    {
        _error = error;
        _thread = new Thread(Run) { IsBackground = true, Name = name };
        _thread.Start();
    }

    /// <summary>Gets whether the caller runs on this thread.</summary>
    public bool IsCurrent => Thread.CurrentThread == _thread;

    /// <summary>Queues work; returns <see langword="false"/> (and drops it) once the thread is disposed.</summary>
    public bool Post(Action work)
    {
        if (_closed)
        {
            return false;
        }

        try
        {
            _work.Add(work);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // Completed: the isolate is gone.
            return false;
        }
    }

    /// <summary>Runs <paramref name="work"/> on the thread and returns its result.</summary>
    public Task<T> RunAsync<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var posted = Post(() =>
        {
            try
            {
                done.TrySetResult(work());
            }
#pragma warning disable CA1031 // The caller gets the exception.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                done.TrySetException(ex);
            }
        });
        if (!posted)
        {
            done.TrySetCanceled();
        }

        return done.Task;
    }

    /// <summary>Stops taking work; the thread ends after the current item.</summary>
    public void Dispose()
    {
        _closed = true;
        try
        {
            _work.CompleteAdding();
        }
        catch (ObjectDisposedException)
        {
            // Already ended.
        }
    }

    private void Run()
    {
        foreach (var work in _work.GetConsumingEnumerable())
        {
            try
            {
                work();
            }
#pragma warning disable CA1031 // A failing item must not stop the isolate's thread.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _error(ex);
            }
        }

        _work.Dispose();
    }
}
