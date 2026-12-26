using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Portal.Storage;

namespace Watchpoint.Portal.Sites;

/// <summary>What requests and check-ins do with an installation, in the caller's transaction.</summary>
internal sealed partial class SiteRegister(PortalDbContext db, TimeProvider time, ILogger<SiteRegister> logger)
{
    /// <summary>What comes for one installation comes one after the other, also before it is known.</summary>
    public async Task<Installation?> LockAsync(string installationId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(6042, hashtext({installationId}))", ct);
        return await db.Installations.SingleOrDefaultAsync(i => i.Id == installationId, ct);
    }

    /// <summary>Raises a flag, unless one of the kind waits for a person already.</summary>
    public async Task FlagAsync(string installationId, FlagKind kind, object details, CancellationToken ct)
    {
        if (await db.Flags.AnyAsync(f => f.InstallationId == installationId && f.Kind == kind && f.ClosedAt == null, ct))
        {
            return;
        }

        db.Flags.Add(new SiteFlag
        {
            Id = Guid.CreateVersion7(time.GetUtcNow()),
            InstallationId = installationId,
            Kind = kind,
            Details = JsonSerializer.Serialize(details, JsonSerializerOptions.Web),
            RaisedAt = time.GetUtcNow(),
        });
        LogFlag(kind, installationId);
    }

    [LoggerMessage(6030, LogLevel.Warning, "Flag {Kind} on installation {InstallationId}")]
    private partial void LogFlag(FlagKind kind, string installationId);
}
