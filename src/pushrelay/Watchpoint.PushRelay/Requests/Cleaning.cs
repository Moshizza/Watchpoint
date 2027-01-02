using Microsoft.EntityFrameworkCore;
using Watchpoint.PushRelay.Sites;
using Watchpoint.PushRelay.Storage;
using Watchpoint.PushRelay.Tokens;

namespace Watchpoint.PushRelay.Requests;

/// <summary>Forgets every minute what no longer has to be known.</summary>
internal sealed partial class Cleaning(IServiceScopeFactory scopes, TimeProvider time, ILogger<Cleaning> logger) : BackgroundService
{
    private const int QuotaDays = 31;
    private static readonly TimeSpan _every = TimeSpan.FromMinutes(1);

    public async Task CleanAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RelayDbContext>();
        var now = time.GetUtcNow();
        await db.TakenRequests.Where(t => t.ExpiresAt < now).ExecuteDeleteAsync(ct);
        var counted = now.AddDays(-QuotaDays);
        await db.QuotaUses.Where(u => u.Since < (u.Daily ? counted : now.AddMinutes(-2))).ExecuteDeleteAsync(ct);
        var revoked = now - LicenceRevocation.Kept;
        await db.RevokedLicences.Where(l => l.RevokedAt < revoked).ExecuteDeleteAsync(ct);
        await db.Sites.Where(s => s.RevokedAt < revoked && s.DisabledAt == null).ExecuteDeleteAsync(ct); // One that is switched off stays known as that.
        var unused = now - TokenService.Kept;
        var removed = await db.Tokens.Where(t => t.UsedAt < unused).ExecuteDeleteAsync(ct);
        if (removed > 0)
        {
            LogUnused(removed);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_every, time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await CleanAsync(stoppingToken);
            }
#pragma warning disable CA1031 // The next minute tries again; the service must not end with one failure.
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
#pragma warning restore CA1031
            {
                LogFailed(e.GetType().Name);
            }
        }
    }

    [LoggerMessage(6104, LogLevel.Information, "{Count} phones removed that no site renewed for 90 days")]
    private partial void LogUnused(int count);

    [LoggerMessage(6110, LogLevel.Warning, "What is over was not removed: {Error}")]
    private partial void LogFailed(string error);
}
