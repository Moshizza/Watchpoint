using System.Diagnostics;
using Watchpoint.Integrations.Hosting.Contracts;

namespace Watchpoint.Integrations.Hosting.Internal.Isolated;

/// <summary>A started host process under a resource limiter: exit code, stderr tail (200 lines), exit reason from the limiter.</summary>
internal sealed class LimitedProcess : IHostProcess, ISupervisedHostProcess
{
    private const int TailLines = 200;
    private readonly Process _process;
    private readonly Queue<string> _tail = new();
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<IReadOnlyList<string>, string?> _exitReason;
    private readonly Action _release;

    public LimitedProcess(Process process, Func<IReadOnlyList<string>, string?> exitReason, Action release)
    {
        _process = process;
        _exitReason = exitReason;
        _release = release;
        process.EnableRaisingEvents = true;
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is { } line)
            {
                lock (_tail)
                {
                    _tail.Enqueue(line);
                    while (_tail.Count > TailLines)
                    {
                        _tail.Dequeue();
                    }
                }
            }
        };
        process.OutputDataReceived += (_, _) => { };
        process.Exited += (_, _) => _exited.TrySetResult(SafeExitCode(process));
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();
        if (process.HasExited)
        {
            _exited.TrySetResult(SafeExitCode(process));
        }
    }

    public Task<int> Exited => _exited.Task;

    public string? ExitReason => _exited.Task.IsCompleted ? _exitReason(StderrTail) : null;

    public IReadOnlyList<string> StderrTail
    {
        get
        {
            lock (_tail)
            {
                return [.. _tail];
            }
        }
    }

    public void Kill()
    {
        try
        {
            _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }
    }

    public void Dispose()
    {
        _release();
        _process.Dispose();
    }

    private static int SafeExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch (InvalidOperationException)
        {
            return -1;
        }
    }
}
