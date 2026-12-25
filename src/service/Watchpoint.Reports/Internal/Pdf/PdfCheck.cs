using Microsoft.Extensions.Hosting;

namespace Watchpoint.Reports.Internal.Pdf;

/// <summary>Tries the browser once after the start, and again while it does not work, so that the formats and the health of the system say what is true.</summary>
internal sealed class PdfCheck(PdfBrowser browser, TimeProvider time) : BackgroundService
{
    public static readonly TimeSpan Again = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        do
        {
            await browser.CheckAsync(stoppingToken).ConfigureAwait(false);
            await Task.Delay(Again, time, stoppingToken).ConfigureAwait(false);
        }
        while (browser.Unavailable is not null);
    }
}
