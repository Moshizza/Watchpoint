using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Automations.Internal.History;
using Watchpoint.Automations.Internal.Triggers;
using Watchpoint.Kernel.Shutdown;
using Watchpoint.Kernel.Time;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Automations.Internal.Engine;

/// <summary>
/// Keeps the runs up to date on every node, and runs the engine on the one that holds the lease <c>automations</c> (spec AUT §7, CLU §5). A node that takes the lease
/// knows the runs already; it reads what was written last and goes on.
/// </summary>
/// <param name="journal">The log of the runs.</param>
/// <param name="engine">The engine.</param>
/// <param name="gate">The lease.</param>
/// <param name="time">The clock.</param>
/// <param name="logger">The logger.</param>
/// <param name="history">Copies the runs into the database.</param>
/// <param name="maintenance">Starts automations when maintenance starts or ends.</param>
/// <param name="scriptEvents">Starts automations when a script emits an event.</param>
internal sealed class AutomationService(RunJournal journal, AutomationEngine engine, ILeaseGate gate, TimeProvider time, ILogger<AutomationService> logger, RunHistoryWriter? history = null,
    MaintenanceTriggers? maintenance = null, ScriptEventTriggers? scriptEvents = null)
    : BackgroundService, IOutsideWork
{
    /// <summary>The lease.</summary>
    public const string Lease = "automations";

    private static readonly TimeSpan _follow = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan _retry = TimeSpan.FromSeconds(2);

    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The database, the published automations and the partitions are ready: background services start before them.</summary>
    public void Begin() => _ready.TrySetResult();

    /// <inheritdoc />
    public string Name => "Automations";

    /// <inheritdoc />
    public void BeginNothing()
    {
        // FinishAsync stops at once: the next engine goes on with the runs.
    }

    /// <inheritdoc />
    public Task FinishAsync(CancellationToken ct) => StopAsync(ct);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _ready.Task.WaitAsync(stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await RunAsync(stoppingToken).ConfigureAwait(false);
    }

    private Task RunAsync(CancellationToken stoppingToken) => Task.WhenAll(
        RepeatAsync(async ct =>
        {
            await journal.CatchUpAsync(ct).ConfigureAwait(false);
            await Task.Delay(_follow, time, ct).ConfigureAwait(false);
        }, stoppingToken),
        RepeatAsync(async ct =>
        {
            var lost = await gate.WaitUntilHeldAsync(Lease, ct).ConfigureAwait(false);
            using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, lost);
            await engine.RunAsync(either.Token).ConfigureAwait(false);
        }, stoppingToken),
        history is null ? Task.CompletedTask : RepeatAsync(async ct =>
        {
            var lost = await gate.WaitUntilHeldAsync(Lease, ct).ConfigureAwait(false);
            using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, lost);
            await journal.CatchUpAsync(either.Token).ConfigureAwait(false);
            await history.RunAsync(either.Token).ConfigureAwait(false);
        }, stoppingToken),
        maintenance is null ? Task.CompletedTask : RepeatAsync(async ct =>
        {
            var lost = await gate.WaitUntilHeldAsync(Lease, ct).ConfigureAwait(false);
            using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, lost);
            await maintenance.RunAsync(either.Token).ConfigureAwait(false);
        }, stoppingToken),
        scriptEvents is null ? Task.CompletedTask : RepeatAsync(async ct =>
        {
            var lost = await gate.WaitUntilHeldAsync(Lease, ct).ConfigureAwait(false);
            using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, lost);
            await scriptEvents.RunAsync(either.Token).ConfigureAwait(false);
        }, stoppingToken));

    private async Task RepeatAsync(Func<CancellationToken, Task> work, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await work(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The node stops, or the lease is lost: wait for it again.
            }
#pragma warning disable CA1031 // The loop must go on, else no automation ever runs again on this node.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                if (ex is PipelineException { Error.Code.Value: PipelineErrors.LogUnavailableCode })
                {
                    AutomationsLog.WaitingForLog(logger, ex.Message);
                }
                else
                {
                    AutomationsLog.EngineFailed(logger, ex);
                }

                await Task.Delay(_retry, time, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }
}
