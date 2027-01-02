using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Footprints;
using Watchpoint.Licensing.Internal.Storage;

namespace Watchpoint.Licensing.Internal.Requests;

/// <summary>
/// The hashed footprint each node writes of itself (spec LIC §8), so that a request made on one node names them all.
/// </summary>
internal sealed class NodeFootprints(IDbContextFactory<LicensingDbContext> dbFactory, IFootprintCollector collector, TimeProvider time,
    LicensingOptions options, ChipKeys? chip = null, ILogger<NodeFootprints>? logger = null)
{
    private string? _told;

    public string Self => options.NodeId;

    /// <summary>Writes this node's footprint when it is new or has changed.</summary>
    public async Task RecordAsync(CancellationToken ct)
    {
        var collected = collector.Collect();
        // A container without a host id has no footprint: only an online-validated licence works there.
        var reading = collected.IsSuccess ? collected.Value : FootprintReading.Of(Footprint.Create(new Dictionary<FootprintComponentKind, string?>()));
        Tell(reading);
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.NodeFootprints.AsTracking().FirstOrDefaultAsync(n => n.NodeId == Self, ct).ConfigureAwait(false);

        // Of several disks the one that was named before, so that one more of them changes nothing.
        var footprint = row is null ? reading.Footprint : reading.For(Read(row));
        var text = JsonSerializer.Serialize(new SortedDictionary<string, string?>(footprint.Components.ToDictionary(), StringComparer.Ordinal));
        var key = chip is null ? null : (await chip.ReadAsync(ct).ConfigureAwait(false)).Key;
        if (row is null)
        {
            row = new NodeFootprintRecord { NodeId = Self };
            db.NodeFootprints.Add(row);
        }
        else if (row.Version == footprint.V && row.Components == text && row.ChipKey == key)
        {
            return;
        }

        row.Version = footprint.V;
        row.Components = text;
        row.ChipKey = key;
        row.SeenAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The footprints and keys of the named nodes that have written one.</summary>
    public async Task<IReadOnlyDictionary<string, NodeFootprint>> ReadAsync(IReadOnlyCollection<string> nodes, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.NodeFootprints.Where(n => nodes.Contains(n.NodeId)).ToListAsync(ct).ConfigureAwait(false);
        return rows.ToDictionary(r => r.NodeId,
            r => new NodeFootprint(r.NodeId, Read(r), r.ChipKey), StringComparer.Ordinal);
    }

    private static Footprint Read(NodeFootprintRecord row) => new(row.Version, JsonSerializer.Deserialize<Dictionary<string, string?>>(row.Components)!);

    // Once for each answer.
    private void Tell(FootprintReading reading)
    {
        var absent = string.Join(", ", reading.Absent.OrderBy(a => a.Key).Select(a => $"{a.Key.WireName()} ({a.Value})"));
        if (absent != (Interlocked.Exchange(ref _told, absent) ?? string.Empty) && logger is not null)
        {
            LicensingLog.PartsAbsent(logger, Self, absent.Length == 0 ? "none" : absent);
        }
    }
}
