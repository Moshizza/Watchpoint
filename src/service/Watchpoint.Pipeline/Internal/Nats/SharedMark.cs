namespace Watchpoint.Pipeline.Internal.Nats;

/// <summary>
/// One mark for all who wait for the end of a stream (spec PIP §5.4). A mark proves the end for a question that was asked before it was written, so who
/// comes while one is on its way shares the next one.
/// </summary>
internal sealed class SharedMark(Func<Task<long>> write)
{
    private readonly Lock _gate = new();
    private Task _running = Task.CompletedTask;
    private Task<long>? _next;

    /// <summary>Returns the sequence of a mark that is written after this call.</summary>
    public Task<long> WriteAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            if (_next is null)
            {
                _next = WriteAfterAsync(_running);
                _running = _next;
            }

            return _next.WaitAsync(ct);
        }
    }

    private async Task<long> WriteAfterAsync(Task before)
    {
        // Not in the caller's lock, and not before the one on its way has ended, however it ended.
        await Task.Yield();
        await before.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        lock (_gate)
        {
            _next = null;
        }

        return await write().ConfigureAwait(false);
    }
}
