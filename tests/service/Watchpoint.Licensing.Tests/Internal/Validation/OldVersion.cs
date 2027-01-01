using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Licensing.Internal.Validation;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Validation;

/// <summary>Writes what the versions before the signed record kept, as they did: rows, and files in the folder of a node.</summary>
internal static class OldVersion
{
    private static readonly string _key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static string Sign(string text) => Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(_key), Encoding.UTF8.GetBytes(text)));

    private static string Text(DateTimeOffset at) => at.ToString("O", CultureInfo.InvariantCulture);

    public static async Task WriteRowsAsync(IDbContextFactory<LicensingDbContext> database, SiteRecord record, bool knowsEnd = true)
    {
        await using var db = await database.CreateDbContextAsync(Ct);
        await db.ClockGuard.ExecuteDeleteAsync(Ct);
        await db.Trial.ExecuteDeleteAsync(Ct);
        await db.Findings.ExecuteDeleteAsync(Ct);
        await db.Records.ExecuteDeleteAsync(Ct);
        db.ClockGuard.Add(new ClockGuardRecord
        {
            Id = 1, MaxSeenUtc = record.Time, Resets = record.Resets, SigningKey = _key,
            Signature = Sign(record.Resets == 0 ? Text(record.Time) : record.Resets.ToString(CultureInfo.InvariantCulture) + "|" + Text(record.Time)),
        });
        if (record.TrialStart is { } started)
        {
            db.Trial.Add(new TrialRecord { InstallationId = "site", StartedAt = started, SigningKey = _key, Signature = Sign("site|" + Text(started)) });
        }

        db.Findings.AddRange(record.Findings.Select(f => new LicenceFindingRecord
        {
            Id = Guid.CreateVersion7(), Kind = f.Kind, Node = f.Node, Since = f.Since, GraceUntil = knowsEnd ? f.GraceUntil : null, EndedAt = knowsEnd ? f.EndedAt : null,
        }));
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>The files of one node. Those of this version are gone.</summary>
    public static void WriteFiles(string folder, SiteRecord record, StoredStatus? status, ClockMemory? clock = null)
    {
        folder = Path.Combine(folder, "licensing");
        Directory.CreateDirectory(folder);
        File.Delete(Path.Combine(folder, "record.json"));
        var guard = new ClockGuardFileRecord(record.Time, Sign(record.Resets == 0 ? Text(record.Time) : record.Resets.ToString(CultureInfo.InvariantCulture) + "|" + Text(record.Time)),
            _key, record.Resets, clock);
        Write("clock-guard.json", System.Text.Json.JsonSerializer.Serialize(guard, LicensingJsonContext.Default.ClockGuardFileRecord));
        if (record.TrialStart is { } started)
        {
            Write("trial.json", System.Text.Json.JsonSerializer.Serialize(new TrialFileRecord("site", started, Sign("site|" + Text(started)), _key), LicensingJsonContext.Default.TrialFileRecord));
        }

        if (status is not null)
        {
            Write("last-status.json", System.Text.Json.JsonSerializer.Serialize(status, LicensingJsonContext.Default.StoredStatus));
        }

        void Write(string name, string text) => File.WriteAllText(Path.Combine(folder, name), text);
    }

    public static async Task<SiteRecord> ReadAsync(IDbContextFactory<LicensingDbContext> database)
    {
        await using var db = await database.CreateDbContextAsync(Ct);
        var signed = JsonNode.Parse((await db.Records.SingleAsync(Ct)).Document)!;
        return System.Text.Json.JsonSerializer.Deserialize((string)signed["text"]!, LicensingJsonContext.Default.SiteRecord)!;
    }
}
