using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Licensing.Internal.Validation;

namespace Watchpoint.Licensing.Internal.Activation;

/// <summary>
/// Every node reaches the state of a licence imported on another one (spec LIC §9): it looks at which row is current and
/// asks for a validation when that is not the one it evaluated.
/// </summary>
internal sealed class LicenceWatch(
    IDbContextFactory<LicensingDbContext> dbFactory,
    LicenceValidator validator,
    ValidationScheduler scheduler,
    LicensingOptions options,
    TimeProvider time,
    ILogger<LicenceWatch> logger) : BackgroundService
{
    public async Task CheckAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var current = await db.Licences.Where(l => l.Current).Select(l => (Guid?)l.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        // Before the first evaluation the start of the node is still to run it.
        if (validator.Cached is not null && current != validator.EvaluatedLicence)
        {
            scheduler.RequestRun();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.CurrentLicenceCheckInterval, time);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await CheckAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LicensingLog.ValidationFailed(logger, ex);
            }
        }
    }
}
