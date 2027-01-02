using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Configuration;
using Watchpoint.Scripting.Internal.Gateway;
using Watchpoint.Scripting.Internal.Storage;

namespace Watchpoint.Scripting.Internal.Host;

/// <summary>
/// Looks after the devices that scripts define (SCR §8 <i>Virtual devices</i>), on the node that runs the scripts and nowhere else: their server is offline while the script does
/// not run, and they go with the script. A node that stops or loses the lease says nothing: another one goes on, and the devices stay as they are.
/// </summary>
internal sealed class DeviceCare(IRegistryReader registry, IRegistryWriter writer, IObservationIngest ingest, IScriptStore store, ScriptHostManager host, TimeProvider time, ILoggerFactory loggers)
{
    /// <summary>How often it looks.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(10);

    /// <summary>How long a script may not run for a reason that passes, such as a new start of the script host, before its devices are offline.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private readonly ILogger _logger = loggers.CreateLogger("Watchpoint.Scripting");
    private readonly ScriptDevices _devices = new(registry);

    /// <summary>Looks until this node runs the scripts no more.</summary>
    /// <param name="tried">What became of the deployment of a script on this node: <see langword="null"/> while it was not tried, else the error, empty for none.</param>
    /// <param name="ct">The lease went, or the node stops.</param>
    /// <returns>A task.</returns>
    public async Task RunAsync(Func<Guid, string?> tried, CancellationToken ct)
    {
        var away = new Dictionary<Guid, DateTimeOffset>();
        var told = false;
        while (true)
        {
            try
            {
                await LookAsync(tried, away, ct).ConfigureAwait(false);
                told = false;
            }
#pragma warning disable CA1031 // The database or the log is away for a moment: it is tried again.
            catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
                if (!told)
                {
                    ScriptingLog.DevicesNotLookedAfter(_logger, ex);
                    told = true;
                }
            }

            await Task.Delay(Every, time, ct).ConfigureAwait(false);
        }
    }

    private async Task LookAsync(Func<Guid, string?> tried, Dictionary<Guid, DateTimeOffset> away, CancellationToken ct)
    {
        // The servers first: one that a script made after this is not taken for one without a script.
        var servers = _devices.Servers();
        if (servers.Count == 0)
        {
            return;
        }

        var scripts = (await store.ListAsync(ct).ConfigureAwait(false)).ToDictionary(s => s.Id);
        List<Observation> said = [];
        foreach (var server in servers)
        {
            var id = server.ConnectionId.Value;
            if (!scripts.TryGetValue(id, out var script))
            {
                await RemoveAsync(server, ct).ConfigureAwait(false);
            }
            else if (Runs(script, tried(id), away) is { } runs)
            {
                said.Add(new Observation
                {
                    Id = Guid.CreateVersion7(), Kind = ObservationKind.Health, Server = server.Id, Connection = server.ConnectionId,
                    Health = new HealthReport(runs ? Connectivity.Online : Connectivity.Offline, [], null),
                });
            }
        }

        // What is known already changes nothing and writes nothing (PIP §6.3).
        if (said.Count > 0 && (await ingest.IngestAsync(said, ct).ConfigureAwait(false)).Rejected is { Count: > 0 } rejected)
        {
            throw new PipelineException(rejected[0].Error);
        }
    }

    /// <summary>Whether a script runs; <see langword="null"/> while that cannot be said yet.</summary>
    private bool? Runs(ScriptRecord script, string? tried, Dictionary<Guid, DateTimeOffset> away)
    {
        using var document = JsonDocument.Parse(script.Document);
        if (!ScriptReader.Enabled(document.RootElement))
        {
            return false;
        }

        var state = host.GetState(script.Id);
        if (state is { Suspended: true })
        {
            return false;
        }

        if (state is { Deployed: true })
        {
            away.Remove(script.Id);
            return true;
        }

        if (tried is null)
        {
            return null;
        }

        // It did not load, and no earlier version runs either.
        if (tried.Length > 0 && tried != ScriptErrors.HostUnavailable)
        {
            return false;
        }

        var now = time.GetUtcNow();
        away.TryAdd(script.Id, now);
        return now - away[script.Id] < Patience ? null : false;
    }

    /// <summary>The script was deleted, or a backup brought back a site without it.</summary>
    private async Task RemoveAsync(Server server, CancellationToken ct)
    {
        var devices = _devices.Of(server.Id).Count;
        var removed = await writer.ApplyAsync(new RegistryChangeBatch([new RegistryChange.DeleteServer(server.Id, DeleteDevices: true)]),
            new ChangeContext(null, ScriptServers.OriginOf(server.ConnectionId)), ct).ConfigureAwait(false);
        if (removed.IsSuccess)
        {
            ScriptingLog.DevicesRemoved(_logger, server.ConnectionId.Value, devices);
        }
        else if (removed.Error.Kind != Kernel.Results.ErrorKind.NotFound)
        {
            throw new InvalidOperationException(removed.Error.Code.Value);
        }
    }
}
