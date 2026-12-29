using Watchpoint.Hosting;
using Watchpoint.Hosting.Supervision;

namespace Watchpoint.Host.Nats;

/// <summary>
/// Starts the bundled NATS server (spec HST §7.4, <c>Nats:Mode = Bundled</c>) before any module needs it: version
/// check, the event log of the first node of a cluster (CLU §4.3), generated configuration, supervised start, then a real client connection.
/// </summary>
public sealed partial class BundledNatsStartupTask(
    ISupervisor supervisor,
    NatsProcessSpecFactory factory,
    FirstNodeConversion firstNode,
    EventLogDiskGuard disk,
    TimeProvider timeProvider,
    ILogger<BundledNatsStartupTask> logger) : IStartupTask
{
    private static readonly TimeSpan _clientTimeout = TimeSpan.FromSeconds(30);

    /// <inheritdoc />
    public StartupPhase Phase => StartupPhase.Infrastructure;

    /// <inheritdoc />
    public int Order => 0;

    /// <inheritdoc />
    public string Name => "BundledNats";

    /// <inheritdoc />
    public async Task ExecuteAsync(CancellationToken ct)
    {
        disk.Prepare();
        var version = await factory.ReadVersionAsync(timeProvider, ct).ConfigureAwait(false);
        await firstNode.RunAsync(ct).ConfigureAwait(false);
        var handle = await supervisor.StartAsync(factory.Create(), ct).ConfigureAwait(false);
        if (handle.State != SupervisedProcessState.Running)
        {
            throw new SupervisorException(
                HostErrors.ProcessFailed(handle.Name), $"Bundled NATS server did not start: {handle.LastExitReason ?? handle.State.ToString()}.");
        }

        var endpoint = factory.Endpoint();
        await firstNode.HelpToStartAsync(NatsClientCheck.WaitUntilUsableAsync(endpoint, _clientTimeout, timeProvider, ct), ct).ConfigureAwait(false);
        await firstNode.ForgetOldLogAsync(ct).ConfigureAwait(false);
        LogBundledNatsReady(logger, version, endpoint.Url, handle.Pid ?? 0);
    }

    [LoggerMessage(EventId = 1161, Level = LogLevel.Information, Message = "Bundled NATS server {Version} ready at {Url} (pid {Pid})")]
    private static partial void LogBundledNatsReady(ILogger logger, Version version, string url, int pid);
}
