using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Registry.Internal;

/// <summary>In a cluster, reads every <see cref="Interval"/> what the other nodes changed in the registry (REG §7.1); alone it does nothing.</summary>
internal sealed class RegistryFollower(RegistryWriter registry, TimeProvider clock, ILogger<RegistryFollower> logger, IWorkOwnership? ownership = null)
    : BackgroundService, IRegistryCatchUp
{
    /// <summary>How often a node of a cluster looks for changes of the others.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    /// <summary>A read that takes longer is given up: a connection to a server that is gone must not hold up the next one.</summary>
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    private readonly Lock _sync = new();
    private Task _running = Task.CompletedTask;
    private Task? _next;
    private bool _failing;

    /// <inheritdoc />
    public bool HasOtherNodes => ownership is { IsClustered: true };

    /// <inheritdoc />
    public Task CatchUpAsync(CancellationToken ct)
    {
        lock (_sync)
        {
            // The one that runs may have read the revision already: this call belongs to the next.
            _next ??= Task.Run(() => CompareAfterAsync(_running), CancellationToken.None);
            return _next.WaitAsync(ct);
        }
    }

    private async Task CompareAfterAsync(Task before)
    {
        await before.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        lock (_sync)
        {
            _running = _next!;
            _next = null;
        }

        using var timeout = new CancellationTokenSource(ReadTimeout, clock);
        await registry.CatchUpAsync(timeout.Token).ConfigureAwait(false);
    }

    /// <summary>Reads once; a failure is logged once per outage.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task ReadOnceAsync(CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(ReadTimeout, clock);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            await registry.CatchUpAsync(both.Token).ConfigureAwait(false);
            if (_failing)
            {
                RegistryLog.CatchUpWorksAgain(logger);
            }

            _failing = false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (!_failing)
            {
                RegistryLog.CatchUpFailed(logger, ex);
            }

            _failing = true;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!HasOtherNodes)
        {
            return;
        }

        try
        {
            while (true)
            {
                await Task.Delay(Interval, clock, stoppingToken).ConfigureAwait(false);
                await ReadOnceAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
