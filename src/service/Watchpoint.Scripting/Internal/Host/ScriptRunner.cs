using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Shutdown;
using Watchpoint.Kernel.Time;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Configuration;
using Watchpoint.Scripting.Internal.Hooks;
using Watchpoint.Scripting.Internal.Storage;

namespace Watchpoint.Scripting.Internal.Host;

/// <summary>
/// Runs the published scripts on the node that holds the lease <c>scripts</c> (spec SCR §6, CLU §5): deploys what was published and removes what is gone. A
/// node that loses the lease ends its script host and answers no call any more; the next one begins with nothing but the published scripts.
/// </summary>
internal sealed class ScriptRunner(IScriptStore store, ScriptHostManager host, ILeaseGate gate, IEnumerable<IScriptObserver> observers, TimeProvider time, ILoggerFactory loggers, DeviceCare? care = null, HookRuns? hooks = null)
    : BackgroundService, IOutsideWork
{
    /// <summary>The lease.</summary>
    public const string Lease = "scripts";

    /// <summary>How long it waits before it tries again what the script host, the licence or the database did not let it do.</summary>
    public static readonly TimeSpan Retry = TimeSpan.FromSeconds(10);

    private readonly ILogger _logger = loggers.CreateLogger("Watchpoint.Scripting");
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<bool> _changed = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    /// <inheritdoc />
    public string Name => "Scripts";

    /// <summary>The database and the modules that scripts reach are ready: background services start before them.</summary>
    public void Begin() => _ready.TrySetResult();

    /// <summary>Scripts were published, by this node or another one.</summary>
    public void Changed() => _changed.Writer.TryWrite(true);

    /// <inheritdoc />
    public void BeginNothing()
    {
        // FinishAsync stops at once.
    }

    /// <inheritdoc />
    public Task FinishAsync(CancellationToken ct) => StopAsync(ct);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _ready.Task.WaitAsync(stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var lost = await gate.WaitUntilHeldAsync(Lease, stoppingToken).ConfigureAwait(false);
                using var either = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lost);
                host.Hold(either.Token);
                try
                {
                    var known = new ConcurrentDictionary<Guid, Known>();
                    await Task.WhenAll(RunAsync(known, either.Token), care?.RunAsync(id => known.TryGetValue(id, out var tried) ? tried.Error ?? string.Empty : null, either.Token) ?? Task.CompletedTask, hooks?.RunAsync(either.Token) ?? Task.CompletedTask)
                        .ConfigureAwait(false);
                }
                finally
                {
                    host.Release();
                }
            }
            catch (OperationCanceledException)
            {
                // The lease went, or the node stops.
            }
        }
    }

    private async Task RunAsync(ConcurrentDictionary<Guid, Known> known, CancellationToken ct)
    {
        while (true)
        {
            _changed.Reader.TryRead(out _);
            var settled = false;
            try
            {
                settled = await DeployAsync(known, ct).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The database is away for a moment: the scripts that run go on, and it is tried again.
            catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
                ScriptingLog.NotRead(_logger, ex);
            }

            var changed = _changed.Reader.WaitToReadAsync(ct).AsTask();
            await Task.WhenAny(settled ? [changed] : [changed, Task.Delay(Retry, time, ct)]).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>Makes the script host run what is published; <see langword="false"/> when something has to be tried again.</summary>
    private async Task<bool> DeployAsync(ConcurrentDictionary<Guid, Known> known, CancellationToken ct)
    {
        var rows = (await store.ListAsync(ct).ConfigureAwait(false)).ToDictionary(r => r.Id);
        foreach (var id in known.Keys.Where(k => !rows.ContainsKey(k)))
        {
            await host.UndeployAsync(id, ct).ConfigureAwait(false);
            known.TryRemove(id, out _);
        }

        var settled = true;
        await Parallel.ForEachAsync(rows.Values, new ParallelOptions { MaxDegreeOfParallelism = ScriptHostManager.LoadingAtOnce, CancellationToken = ct }, async (row, token) =>
        {
            if (!await DeployAsync(row, known, token).ConfigureAwait(false))
            {
                Volatile.Write(ref settled, false);
            }
        }).ConfigureAwait(false);
        return Volatile.Read(ref settled);
    }

    private async Task<bool> DeployAsync(ScriptRecord row, ConcurrentDictionary<Guid, Known> known, CancellationToken ct)
    {
        var before = known.GetValueOrDefault(row.Id);
        if (before is { Settled: true } && before.IsOf(row))
        {
            return true;
        }

        // Another script that came with the id of one that was deleted: nothing of the old one goes on.
        if (before is not null && !before.IsOf(row) && row.Version <= before.Version)
        {
            await host.UndeployAsync(row.Id, ct).ConfigureAwait(false);
        }

        using var content = JsonDocument.Parse(row.Document);
        var script = ScriptReader.Read(row.Id, row.Version, content.RootElement);
        var deployed = await host.DeployAsync(script, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var error = deployed.IsSuccess ? null : deployed.Error.Code.Value;
        var settled = error is not (ScriptErrors.HostUnavailable or ScriptErrors.LicenceMissing);
        known[row.Id] = new Known(row.Version, row.PublishedAt, settled, error);

        // Once for each version and reason. That the script host is away is said of the host (log 3001, 3003), not of every script.
        if (error is not (null or ScriptErrors.HostUnavailable) && !(before is not null && before.IsOf(row) && before.Error == error))
        {
            foreach (var observer in observers)
            {
                observer.OnNotDeployed(row.Id, row.Key, row.Version, error);
            }
        }

        return settled;
    }

    private sealed record Known(long Version, DateTimeOffset PublishedAt, bool Settled, string? Error)
    {
        public bool IsOf(ScriptRecord row) => Version == row.Version && PublishedAt == row.PublishedAt;
    }
}
