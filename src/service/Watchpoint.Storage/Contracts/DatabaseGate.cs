namespace Watchpoint.Storage.Contracts;

/// <summary>
/// Opens when this program may write to the databases: its version fits (spec STO §6.3). What starts before the migrations and writes by itself waits for it.
/// </summary>
public sealed class DatabaseGate
{
    private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets a task that ends when the databases may be written; it never does when the start is refused.</summary>
    public Task Opened => _opened.Task;

    /// <summary>Lets everybody write.</summary>
    public void Open() => _opened.TrySetResult();
}
