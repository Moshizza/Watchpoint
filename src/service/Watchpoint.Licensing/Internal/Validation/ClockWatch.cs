using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Licensing.Contracts;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>Notices a change of the system clock while the service runs, and tells it: a system event, an audit entry, and a new evaluation (spec LIC §7.6).</summary>
internal sealed class ClockWatch(LicenceRecords records, ValidationScheduler scheduler, LicensingOptions options, IAuditSink audit, TimeProvider time,
    ILogger<ClockWatch> logger, ILicenceClockEvents? events = null) : BackgroundService
{
    public async Task CheckAsync(CancellationToken ct)
    {
        if (records.Clock.TakeChange() is not { } change)
        {
            return;
        }

        try
        {
            if (events is not null)
            {
                await events.PublishAsync(change, ct).ConfigureAwait(false);
            }

            await audit.WriteAsync(new AuditRecord(new AuditAction("licence.clockChanged"), AuditOutcome.Success, AuditActor.System("licensing"), [], null,
                Details(change), AuditSeverity.Sensitive), ct).ConfigureAwait(false);
        }
        catch
        {
            records.Clock.GiveBack(change);
            throw;
        }

        LicensingLog.ClockChanged(logger, change.Before, change.After, change.AtStart, change.More);
        scheduler.RequestRun();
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
                LicensingLog.ClockChangeNotTold(logger, ex);
            }
        }
    }

    private JsonElement Details(SystemClockChange change)
    {
        using var document = JsonDocument.Parse(new JsonObject
        {
            ["node"] = options.NodeId,
            ["before"] = change.Before.ToString("O", CultureInfo.InvariantCulture),
            ["after"] = change.After.ToString("O", CultureInfo.InvariantCulture),
            ["seconds"] = (long)change.By.TotalSeconds,
            ["atStart"] = change.AtStart,
            ["more"] = change.More,
        }.ToJsonString());
        return document.RootElement.Clone();
    }
}
