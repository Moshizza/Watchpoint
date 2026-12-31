namespace Watchpoint.Commands.Internal;

/// <summary>
/// Whether this node knows every client key of the idempotency window (spec CMD §8.2). It knows what it read at its start
/// (<see cref="ClientKeyReader"/>) and every record it applied since. A stored snapshot that is further than both skips records: they are read
/// too. Until then a key that is not known may still belong to a command.
/// </summary>
internal sealed class ClientKeyCoverage
{
    private readonly Lock _gate = new();
    private TaskCompletionSource _complete = New();
    private TaskCompletionSource _wanted = New();
    private long _read = -1;
    private long _needed;
    private int _stream;

    /// <summary>Whether a key that is not known was not used.</summary>
    public bool IsComplete
    {
        get
        {
            lock (_gate)
            {
                return _read >= _needed;
            }
        }
    }

    /// <summary>Ends when <see cref="IsComplete"/>.</summary>
    public Task Complete
    {
        get
        {
            lock (_gate)
            {
                return _complete.Task;
            }
        }
    }

    /// <summary>Ends when there is something to read.</summary>
    public Task Wanted
    {
        get
        {
            lock (_gate)
            {
                return _read < _needed ? Task.CompletedTask : _wanted.Task;
            }
        }
    }

    /// <summary>A partition goes on after <paramref name="position"/>, and this node did not apply all the records up to there.</summary>
    public void Skipped(long position)
    {
        lock (_gate)
        {
            _needed = Math.Max(_needed, position);
            if (_read >= _needed)
            {
                return;
            }

            if (_complete.Task.IsCompleted)
            {
                _complete = New();
            }

            _wanted.TrySetResult();
        }
    }

    /// <summary>The log was replaced: what is new begins after <paramref name="position"/>, and higher numbers mean other records.</summary>
    public void Replaced(long position)
    {
        lock (_gate)
        {
            _stream++;
            _read = Math.Min(_read, position);
            _needed = Math.Min(_needed, position);
            Settle();
        }
    }

    /// <summary>A reading begins: up to where was read before (-1: never), and what <see cref="End"/> wants to know.</summary>
    public (long Read, int Stream) Begin()
    {
        lock (_gate)
        {
            return (_read, _stream);
        }
    }

    /// <summary>The records up to <paramref name="position"/> were read.</summary>
    /// <returns><see langword="false"/>: the log was replaced meanwhile, and it counts for nothing.</returns>
    public bool End(int stream, long position)
    {
        lock (_gate)
        {
            if (stream != _stream)
            {
                return false;
            }

            _read = Math.Max(_read, position);
            Settle();
            return true;
        }
    }

    private void Settle()
    {
        if (_read < _needed)
        {
            return;
        }

        _wanted = _wanted.Task.IsCompleted ? New() : _wanted;
        _complete.TrySetResult();
    }

    private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
