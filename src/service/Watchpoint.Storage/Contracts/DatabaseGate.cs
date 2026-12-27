namespace Watchpoint.Storage.Contracts;

/// <summary>
/// Opens when this program may write to the databases: its version fits (spec STO §6.3). What starts before the migrations and writes by itself waits for it.
/// </summary>
public sealed class DatabaseGate
{
    private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile Func<CancellationToken, Task<bool>>? _newer;

    /// <summary>Gets a task that ends when the databases may be written; it never does when the start is refused.</summary>
    public Task Opened => _opened.Task;

    /// <summary>Lets everybody write.</summary>
    /// <param name="newer">Reads whether the databases are of a newer version than this program by now.</param>
    public void Open(Func<CancellationToken, Task<bool>>? newer = null)
    {
        _newer = newer;
        _opened.TrySetResult();
    }

    /// <summary>
    /// Whether a newer version has shaped the tables, functions and settings of the databases. This program then uses them as they are: its own scripts would
    /// set back what the newer one made. Read again every time, because another node can be updated while this one runs.
    /// </summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>True when this program must not change the shape of anything.</returns>
    public Task<bool> IsNewerAsync(CancellationToken ct) => _newer?.Invoke(ct) ?? Task.FromResult(false);
}
