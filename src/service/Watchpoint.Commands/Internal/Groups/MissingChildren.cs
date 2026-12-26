using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Watchpoint.Commands.Internal.Groups;

/// <summary>
/// Closes the gaps a node leaves that stops while it asks for the commands of a group (spec CMD §10): once the time of the group is over, the
/// node that writes the groups has the missing commands recorded, so that they expire and the group ends.
/// </summary>
internal sealed class MissingChildren(GroupCommandCoordinator groups, CommandService commands, TimeProvider time, ILogger<MissingChildren> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    /// <summary>Looks once.</summary>
    internal async Task CheckAsync()
    {
        foreach (var (group, targets) in groups.Missing())
        {
            CommandsLog.ChildrenMissing(logger, group.Id.Value, targets.Count);
            try
            {
                await commands.RequestMissingAsync(group, targets).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Whatever it is: said, and tried again. It must not end the host.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                CommandsLog.MissingNotRequested(logger, ex);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await CheckAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Node stopping.
        }
    }
}
