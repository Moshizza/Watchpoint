using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal.Lifecycle;

namespace Watchpoint.Files.Internal.Copies;

/// <summary>Copies files while this node runs in a cluster: at once when there is news, and every half minute.</summary>
internal sealed class FileCopyService(IServiceProvider services, FileStoreStatus status, ILogger<FileCopyService> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (services.GetService<IFileTransport>() is not { } transport)
        {
            return;
        }

        // Not before the schema is there and the temporary files of the last run are gone.
        await status.Started.Task.WaitAsync(stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        var copies = services.GetRequiredService<FileCopies>();
        transport.News += copies.Wake;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var more = false;
                try
                {
                    more = await copies.StepAsync(stoppingToken).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // The next step tries again; the node goes on.
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
#pragma warning restore CA1031
                {
                    FilesLog.CopyStepFailed(logger, ex);
                }

                if (!more)
                {
                    await copies.WaitAsync(Interval, stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            transport.News -= copies.Wake;
        }
    }
}
