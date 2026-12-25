using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Registry.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Registry.Internal;

/// <summary>In a cluster, reads every <see cref="Interval"/> what the other nodes changed in the registry (REG §7.1); alone it does nothing.</summary>
internal sealed class RegistryFollower(RegistryWriter registry, TimeProvider clock, ILogger<RegistryFollower> logger, IWorkOwnership? ownership = null)
    : BackgroundService, IRegistryCatchUp, ISelfRevisionedPart
{
    /// <summary>How often a node of a cluster looks for changes of the others.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    /// <summary>A read that takes longer is given up: a connection to a server that is gone must not hold up the next one.</summary>
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    /// <summary>After this time without a good comparison health says that this node may be behind.</summary>
    public static readonly TimeSpan BehindAfter = TimeSpan.FromSeconds(60);

    private readonly Lock _sync = new();
    private long _compared = clock.GetTimestamp();
    private Task _running = Task.CompletedTask;
    private Task? _next;
    private bool _failing;

    /// <inheritdoc />
    public bool HasOtherNodes => ownership is { IsClustered: true };

    /// <inheritdoc />
    string ISelfRevisionedPart.Part => "Registry";

    /// <inheritdoc />
    public long Revision => registry.Revision;

    /// <inheritdoc />
    public bool IsBehind => HasOtherNodes && clock.GetElapsedTime(Interlocked.Read(ref _compared)) > BehindAfter;

    /// <inheritdoc cref="IRegistryCatchUp.CatchUpAsync" />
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
        await CompareAsync(timeout.Token).ConfigureAwait(false);
    }

    private async Task CompareAsync(CancellationToken ct)
    {
        var started = clock.GetTimestamp();
        await registry.CatchUpAsync(ct).ConfigureAwait(false);
        Interlocked.Exchange(ref _compared, started);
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
            await CompareAsync(both.Token).ConfigureAwait(false);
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

        // The start-up before this does not count.
        Interlocked.Exchange(ref _compared, clock.GetTimestamp());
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
