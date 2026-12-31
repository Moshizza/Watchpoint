using Microsoft.Extensions.Options;
using Watchpoint.Hosting;
using Watchpoint.Kernel.Shutdown;

namespace Watchpoint.Host;

/// <summary>
/// The first part of a stop (spec HST §5.3): nothing new begins, and what the modules have under way outside ends and is noted, all at the same
/// time, while the event log still runs. It takes half of <c>Shutdown:Timeout</c> at most: the rest is for the pipeline, the snapshot and the
/// event log server.
/// </summary>
/// <param name="work">The work of the modules.</param>
/// <param name="settings">The node settings.</param>
/// <param name="time">The clock.</param>
/// <param name="logger">The logger.</param>
public sealed class OutsideWorkShutdownTask(IEnumerable<IOutsideWork> work, IOptions<NodeSettings> settings, TimeProvider time, ILogger<OutsideWorkShutdownTask> logger) : IShutdownTask
{
    /// <inheritdoc />
    public StartupPhase Phase => StartupPhase.Connections;

    /// <inheritdoc />
    public string Name => "OutsideWork";

    /// <inheritdoc />
    public async Task ExecuteAsync(CancellationToken ct)
    {
        var all = work.ToList();
        foreach (var one in all)
        {
            try
            {
                one.BeginNothing();
            }
            catch (Exception ex)
            {
                HostingLog.LogShutdownTaskFailed(logger, one.Name, ex); // it and the others still finish
            }
        }

        var limit = settings.Value.Shutdown.TimeoutDuration / 2;
        using var over = new CancellationTokenSource(limit, time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, over.Token);
        await Task.WhenAll(all.Select(one => FinishAsync(one, either.Token)));
    }

    private async Task FinishAsync(IOutsideWork one, CancellationToken ct)
    {
        await Task.Yield(); // one that blocks before its first wait does not hold up the others
        var started = time.GetTimestamp();
        try
        {
            await one.FinishAsync(ct).WaitAsync(ct);
            var durationMs = (long)time.GetElapsedTime(started).TotalMilliseconds;
            HostingLog.LogShutdownTaskCompleted(logger, one.Name, durationMs);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            HostingLog.LogShutdownTaskAbandoned(logger, one.Name);
        }
        catch (Exception ex)
        {
            HostingLog.LogShutdownTaskFailed(logger, one.Name, ex);
        }
    }
}
