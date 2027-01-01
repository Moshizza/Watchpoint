using System.Diagnostics;
using System.Globalization;

namespace Watchpoint.Testing.Async;

/// <summary>
/// Says how busy the process and the machine were while a time was measured (Architecture/specs/TST-test-infrastructure.md §4.9): what a red
/// timing test needs to tell a slow product from a machine that had no time for it. It changes no limit.
/// </summary>
public sealed class MachineWatch : IDisposable
{
    private static readonly TimeSpan _pause = TimeSpan.FromMilliseconds(20);

    private readonly Action<Action> _queue;
    private readonly ManualResetEventSlim _stop = new();
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly TimeSpan _collecting = GC.GetTotalPauseDuration();
    private readonly TimeSpan _processor = Environment.CpuUsage.TotalTime;
    private readonly Lock _gate = new();
    private readonly Thread _thread;
    private long? _asked;
    private TimeSpan _longestWait;
    private TimeSpan _latestWake;
    private long _mostQueued;

    /// <summary>Starts to watch.</summary>
    public MachineWatch()
        : this(work => ThreadPool.UnsafeQueueUserWorkItem(static w => w(), work, preferLocal: false))
    {
    }

    /// <summary>Starts to watch a queue of the test.</summary>
    /// <param name="queue">Runs a piece of work some time later.</param>
    internal MachineWatch(Action<Action> queue)
    {
        _queue = queue;

        // A thread of its own: work of the thread pool would wait in the queue that it measures.
        _thread = new Thread(Watch) { IsBackground = true, Name = nameof(MachineWatch) };
        _thread.Start();
    }

    /// <summary>Gets how long a piece of work waited at most until the thread pool began it; one that still waits counts.</summary>
    public TimeSpan LongestWait
    {
        get
        {
            lock (_gate)
            {
                return _asked is { } asked && Stopwatch.GetElapsedTime(asked) is var waiting && waiting > _longestWait ? waiting : _longestWait;
            }
        }
    }

    /// <summary>What was seen so far, in one line for the output of the test.</summary>
    /// <returns>The line.</returns>
    public string Describe()
    {
        var wait = LongestWait;
        lock (_gate)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"In {Stopwatch.GetElapsedTime(_started).TotalMilliseconds:0} ms: work waited {wait.TotalMilliseconds:0} ms at most for the thread pool ({_mostQueued} queued at most, {ThreadPool.ThreadCount} threads now); a thread that slept {_pause.TotalMilliseconds:0} ms woke {_latestWake.TotalMilliseconds:0} ms late at most; garbage collection stopped the process for {(GC.GetTotalPauseDuration() - _collecting).TotalMilliseconds:0} ms; the process used {(Environment.CpuUsage.TotalTime - _processor).TotalMilliseconds:0} ms of {Environment.ProcessorCount} processors; load of the machine {Load()}.");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _stop.Set();
        _thread.Join();
        _stop.Dispose();
    }

    private static string Load() => File.Exists("/proc/loadavg") ? File.ReadAllText("/proc/loadavg").Split(' ')[0] : "unknown";

    private void Watch()
    {
        while (true)
        {
            Ask();
            var slept = Stopwatch.GetTimestamp();
            if (_stop.Wait(_pause))
            {
                return;
            }

            var late = Stopwatch.GetElapsedTime(slept) - _pause;
            lock (_gate)
            {
                _latestWake = late > _latestWake ? late : _latestWake;
                _mostQueued = Math.Max(_mostQueued, ThreadPool.PendingWorkItemCount);
            }
        }
    }

    // One piece of work at a time: the next is asked for when the last one ran.
    private void Ask()
    {
        lock (_gate)
        {
            if (_asked is not null)
            {
                return;
            }

            _asked = Stopwatch.GetTimestamp();
        }

        _queue(Ran);
    }

    private void Ran()
    {
        lock (_gate)
        {
            var waited = Stopwatch.GetElapsedTime(_asked!.Value);
            _longestWait = waited > _longestWait ? waited : _longestWait;
            _asked = null;
        }
    }
}
