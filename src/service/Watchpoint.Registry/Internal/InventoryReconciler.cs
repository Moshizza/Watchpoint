using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Watchpoint.Registry.Internal.Storage;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Registry.Internal;

internal sealed class InventoryReconciler(
    IRegistryReader reader,
    IRegistryWriter writer,
    ITypeCatalog typeCatalog,
    IDbContextFactory<RegistryDbContext> dbContextFactory,
    TimeProvider clock,
    ILogger<InventoryReconciler> logger,
    IRegistryWriteAuthorizer? authorizer = null) : IInventoryReconciler
{
    /// <summary>
    /// The most changes written together (REG §8): up to <see cref="RegistryTouched.Max"/> the other nodes read only what changed, and a part does not hold
    /// up the other writes for long.
    /// </summary>
    internal const int DefaultPartSize = RegistryTouched.Max;

    /// <summary>The start of the origin of an import by hand; the connection follows.</summary>
    internal const string ImportOrigin = "import:";

    /// <summary>What was refused with the last report of a connection, and why.</summary>
    private readonly ConcurrentDictionary<ConnectionId, HashSet<(string NativeId, string Code)>> _told = [];

    /// <summary>Gets the most changes written together (tests: small parts).</summary>
    internal int PartSize { get; init; } = DefaultPartSize;

    public async Task<Result<ReconciliationResult>> ReconcileAsync(
        ConnectionId connection,
        InventoryReport report,
        ReconcileOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(options);

        var now = clock.GetUtcNow();
        var ignored = options.AutoImportNew ? await IgnoredAsync(connection, ct) : [];
        var pass = new InventoryPass(reader, writer, typeCatalog, connection, report, options, ignored, now, PartSize);
        var written = await pass.RunAsync(ct);
        TellRefusals(connection, pass.Refusals, whole: written.IsSuccess);
        foreach (var warning in pass.Warnings)
        {
            RegistryLog.ReconcileWarning(logger, warning.Code, warning.NativeId);
        }

        if (IsDeleted(connection, written))
        {
            return written.Error;
        }

        // Also after a failure: what is not in yet can then be imported by hand.
        var discovered = await UpdateDiscoveredAsync(connection, report, now, ct);
        if (!written.IsSuccess)
        {
            return written.Error;
        }

        var counts = pass.Counts;
        RegistryLog.ConnectionReconciled(logger, connection.Value, counts.Updated, counts.Orphaned, counts.Restored, discovered, counts.Imported);
        return new ReconciliationResult(counts.Unchanged, counts.Updated, counts.Orphaned, counts.Restored, discovered, counts.Imported, pass.Warnings) { LeftOut = pass.LeftOut };
    }

    /// <summary>Whether another node deleted the connection meanwhile (REG §8): that is the end of an import, not a failure.</summary>
    private bool IsDeleted(ConnectionId connection, Result written)
    {
        if (written.IsSuccess || written.Error.Code.Value != RegistryErrors.ConnectionNotFoundCode)
        {
            return false;
        }

        _told.TryRemove(connection, out _);
        RegistryLog.ImportOfDeletedConnection(logger, connection.Value);
        return true;
    }

    private async Task<HashSet<string>> IgnoredAsync(ConnectionId connection, CancellationToken ct)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        return await db.DiscoveredItems.AsNoTracking().Where(d => d.ConnectionId == connection.Value && d.Status == "ignored").Select(d => d.NativeId)
            .ToHashSetAsync(StringComparer.Ordinal, ct);
    }

    /// <summary>The arguments, and each field that is wrong with its reason; the path without the place in the batch, which says nothing here.</summary>
    private static string Details(Error error)
    {
        static string Args(IReadOnlyDictionary<string, object?> args) => string.Join(", ", args.Select(a => $"{a.Key}={a.Value}"));
        return string.Join("; ", error.FieldErrors.Select(f => $"{f.Path.Replace("/changes/0", string.Empty, StringComparison.Ordinal)} {f.Code.Value} {Args(f.Args)}").Prepend(Args(error.Args)).Where(t => t.Length > 0));
    }

    /// <summary>Logs what is refused now and was not with the report before: the same items are refused with every report until somebody does something.</summary>
    private void TellRefusals(ConnectionId connection, IReadOnlyList<InventoryRefusal> refusals, bool whole)
    {
        var told = _told.GetValueOrDefault(connection) ?? [];
        HashSet<(string, string)> now = [.. refusals.Select(r => (r.NativeId, r.Reason.Code.Value))];
        foreach (var refusal in refusals.Where(r => !told.Contains((r.NativeId, r.Reason.Code.Value))))
        {
            RegistryLog.InventoryItemLeftOut(logger, connection.Value, refusal.NativeId, refusal.Name, refusal.Reason.Code.Value, Details(refusal.Reason));
        }

        // A report that ended early says nothing about the rest.
        _told[connection] = whole ? now : [.. told, .. now];
    }

    /// <summary>
    /// The list follows the registry: a device that is there is imported, one that was deleted can be imported again. What a complete report no
    /// longer has cannot be imported any more; what somebody chose to ignore stays ignored if it comes back.
    /// </summary>
    /// <returns>How many items are new on the list.</returns>
    private async Task<int> UpdateDiscoveredAsync(ConnectionId connection, InventoryReport report, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        var items = await db.DiscoveredItems.AsTracking().Where(d => d.ConnectionId == connection.Value).ToDictionaryAsync(d => d.NativeId, StringComparer.Ordinal, ct);
        var servers = reader.GetServersOfConnection(connection).ToDictionary(s => s.NativeId, s => s.Id, StringComparer.Ordinal);
        var added = 0;
        var reported = new HashSet<string>(StringComparer.Ordinal);
        foreach (var device in report.Devices)
        {
            reported.Add(device.NativeId);
            if (!servers.TryGetValue(device.ServerNativeId, out var server) || reader.FindDeviceByNativeId(server, device.NativeId).IsSuccess)
            {
                continue;
            }

            if (!items.TryGetValue(device.NativeId, out var item))
            {
                item = new DiscoveredItemRecord { ConnectionId = connection.Value, NativeId = device.NativeId, Kind = "device", Status = "new", FirstSeen = now };
                db.DiscoveredItems.Add(item);
                items[device.NativeId] = item;
                added++;
            }

            item.ServerNativeId = device.ServerNativeId;
            item.ParentNativeId = device.ParentNativeId;
            item.TypeId = device.Type.Id.ToString();
            item.TypeVersion = device.Type.Version.ToString();
            item.VendorName = device.VendorName;
            item.VendorAttributes = JsonSerializer.Serialize(device.VendorAttributes);
            item.LastSeen = now;
        }

        foreach (var item in items.Values)
        {
            if (servers.Values.Any(s => reader.FindDeviceByNativeId(s, item.NativeId).IsSuccess))
            {
                item.Status = "imported";
            }
            else if (report.IsComplete && !reported.Contains(item.NativeId) && item.Status != "ignored")
            {
                db.DiscoveredItems.Remove(item);
            }
            else if (item.Status == "imported")
            {
                item.Status = "new";
            }
        }

        await db.SaveChangesAsync(ct);
        return added;
    }

    public async Task<IReadOnlyList<DiscoveredItem>> GetDiscoveredAsync(
        ConnectionId connection,
        DiscoveredStatus? status = null,
        CancellationToken ct = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        var query = db.DiscoveredItems.AsNoTracking().Where(d => d.ConnectionId == connection.Value);

        if (status.HasValue)
        {
            var statusStr = status.Value.ToString().ToLowerInvariant();
            query = query.Where(d => d.Status == statusStr);
        }

        var records = await query.ToListAsync(ct);
        return [.. records.Select(DiscoveredDevices.ToItem)];
    }

    public async Task<IReadOnlyDictionary<DiscoveredStatus, int>> CountDiscoveredAsync(ConnectionId connection, CancellationToken ct = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        var counts = await db.DiscoveredItems.AsNoTracking().Where(d => d.ConnectionId == connection.Value).GroupBy(d => d.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() }).ToListAsync(ct);
        return counts.ToDictionary(c => Enum.Parse<DiscoveredStatus>(c.Status, ignoreCase: true), c => c.Count);
    }

    public async Task<Result<ImportOutcome>> ImportAsync(
        ConnectionId connection,
        ImportRequest request,
        ChangeContext ctx,
        IRegistryQuickEditRouter? publish,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(ctx);

        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        var records = await db.DiscoveredItems.AsTracking()
            .Where(d => d.ConnectionId == connection.Value && request.NativeIds.Contains(d.NativeId))
            .ToDictionaryAsync(d => d.NativeId, StringComparer.Ordinal, ct);
        if (records.Count == 0)
        {
            return new ImportOutcome(0, null);
        }

        var now = clock.GetUtcNow();
        var chosen = new InventoryReport([], [.. records.Values.Select(r => new InventoryDevice(r.NativeId, r.ServerNativeId, r.ParentNativeId,
            new TypeRef(TypeId.FromTrusted(r.TypeId), SemVersion.Parse(r.TypeVersion).Value), r.VendorName,
            JsonSerializer.Deserialize<Dictionary<string, WpValue>>(r.VendorAttributes) ?? [], new HashSet<CapabilityId>(), []))], IsComplete: false);
        Error? Refuse(RegistryChangeBatch changes) => ctx.Actor is { } person && authorizer?.MayApply(person, changes) == false
            ? CommonErrors.Forbidden(PermissionCode.FromTrusted(RegistryEndpoints.EditPermission))
            : null;
        var byHand = new ImportByHand(request, ctx with { Origin = ImportOrigin + connection.Value }, Refuse, async changes =>
        {
            // The devices are there: record who brought them before anything else can fail.
            if (publish is not null && ctx.Actor is { } importer)
            {
                await publish.BatchAppliedAsync(new RegistryChangeBatch(changes), importer, ctx.Comment);
            }

            await ImportedAsync(db, changes.OfType<RegistryChange.UpsertDevice>().Select(c => records[c.Device.NativeId]), now);
        });
        var pass = new InventoryPass(reader, writer, typeCatalog, connection, chosen, new ReconcileOptions(AutoImportNew: true, default), new HashSet<string>(), now, PartSize, byHand);

        // All of it before the first part: nobody finds out half way that they may not.
        if (ctx.Actor is { } actor)
        {
            var batch = pass.Preview();
            if (Refuse(batch) is { } forbidden)
            {
                return forbidden;
            }

            if (publish is not null && await publish.RefuseBatchAsync(batch, actor, ct) is { } refused)
            {
                return refused;
            }
        }

        var written = await pass.RunAsync(ct);
        foreach (var refusal in pass.Refusals)
        {
            RegistryLog.InventoryItemLeftOut(logger, connection.Value, refusal.NativeId, refusal.Name, refusal.Reason.Code.Value, Details(refusal.Reason));
        }

        IsDeleted(connection, written);
        return written.IsSuccess ? new ImportOutcome(pass.Counts.Imported, pass.LeftOut) : written.Error;
    }

    /// <summary>Marks the items as imported, whoever waits for it: the devices are there.</summary>
    private static async Task ImportedAsync(RegistryDbContext db, IEnumerable<DiscoveredItemRecord> items, DateTimeOffset now)
    {
        foreach (var item in items)
        {
            item.Status = "imported";
            item.LastSeen = now;
        }

        while (true)
        {
            try
            {
                await db.SaveChangesAsync(CancellationToken.None);
                return;
            }
            catch (StorageException ex) when (ex.InnerException is DbUpdateConcurrencyException { Entries.Count: > 0 } conflict)
            {
                // A reconciliation took these off the list meanwhile; the others are still on it.
                foreach (var gone in conflict.Entries)
                {
                    gone.State = EntityState.Detached;
                }
            }
        }
    }

    public async Task<Result> SetIgnoredAsync(
        ConnectionId connection,
        IReadOnlyList<string> nativeIds,
        bool ignored,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(nativeIds);

        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        var records = await db.DiscoveredItems.AsTracking()
            .Where(d => d.ConnectionId == connection.Value && nativeIds.Contains(d.NativeId))
            .ToListAsync(ct);

        var newStatus = ignored ? "ignored" : "new";
        foreach (var r in records)
        {
            if (r.Status != "imported")
            {
                r.Status = newStatus;
            }
        }

        await db.SaveChangesAsync(ct);
        return Result.Success();
    }
}
