using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Licensing.Internal.Requests;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>
/// Runs <see cref="LicenceValidator.ValidateAsync"/> on a schedule (spec LIC §7): once at start (before the host's
/// <c>Connections</c> phase, triggered by the host's startup task calling <see cref="RunNowAsync"/>), then every
/// <see cref="LicensingOptions.ValidationInterval"/>, and on demand (e.g. after a licence import). The background
/// loop itself never validates before its first wait: it only runs on the configured interval or a
/// <see cref="RequestRun"/>, so it never races the host's own start-up run.
/// </summary>
/// <param name="validator">The validator.</param>
/// <param name="options">The module options (validation interval).</param>
/// <param name="time">Time provider.</param>
/// <param name="logger">Logger.</param>
/// <param name="footprints">What this node writes of its hardware before each run.</param>
/// <param name="cluster">Whether the licence covers this node depends on the members: one that joins or leaves is a reason to look again.</param>
internal sealed class ValidationScheduler(LicenceValidator validator, LicensingOptions options, TimeProvider time, ILogger<ValidationScheduler> logger,
    NodeFootprints? footprints = null, IClusterMembership? cluster = null) : BackgroundService
{
    private readonly Channel<byte> _trigger = Channel.CreateBounded<byte>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    /// <summary>Runs validation immediately (used for the start-up run and after a licence import).</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The computed status.</returns>
    public Task<Contracts.LicenceStatus> RunNowAsync(CancellationToken ct) => validator.ValidateAsync(ct);

    /// <summary>
    /// The run at start: a licence that cannot be evaluated does not stop the node, which keeps the last known state until a
    /// later run succeeds.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task RunAtStartAsync(CancellationToken ct)
    {
        await RecordFootprintAsync(ct).ConfigureAwait(false);
        try
        {
            await validator.ValidateAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LicensingLog.ValidationFailed(logger, ex);
        }

        // From here on: before, the tables may not exist yet.
        if (cluster is not null)
        {
            cluster.Changed += change =>
            {
                if (change.Kind is MembershipChangeKind.Joined or MembershipChangeKind.Left)
                {
                    RequestRun();
                }
            };
        }
    }

    // What this node tells the others of itself; a database that is away leaves it for the next run.
    private async Task RecordFootprintAsync(CancellationToken ct)
    {
        if (footprints is null)
        {
            return;
        }

        try
        {
            await footprints.RecordAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LicensingLog.ValidationFailed(logger, ex);
        }
    }

    /// <summary>Requests a validation run as soon as the background loop next wakes (coalesced with any pending request).</summary>
    public void RequestRun() => _trigger.Writer.TryWrite(0);

    /// <summary>Raised after each background loop run (success or failure), so callers (and tests) can await a cycle deterministically.</summary>
    public event Action? LoopRan;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            // Wait first: the host's start-up task (phase Edge) calls RunNowAsync for the "once at start" run, well
            // after storage migrations (phase Schema) have created wp_licensing's tables. Validating here on this
            // loop's own first iteration, before waiting, would race that migration and fail on every start (the
            // tables not existing yet), since this BackgroundService starts as soon as the host does, independent of
            // the host's own startup-task phase ordering.
            using (var delayCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                var delay = Task.Delay(options.ValidationInterval, time, delayCts.Token);
                var triggered = _trigger.Reader.ReadAsync(delayCts.Token).AsTask();
                var completed = await Task.WhenAny(delay, triggered).ConfigureAwait(false);
                await delayCts.CancelAsync().ConfigureAwait(false);
                try
                {
                    await completed.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // The loser of WhenAny was cancelled by delayCts; expected.
                }
            }

            if (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            await RecordFootprintAsync(stoppingToken).ConfigureAwait(false);
            try
            {
                await validator.ValidateAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LicensingLog.ValidationFailed(logger, ex);
            }

            LoopRan?.Invoke();
        }
    }
}
