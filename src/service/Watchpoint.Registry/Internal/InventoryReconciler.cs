using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Watchpoint.Registry.Internal.Storage;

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

    public async Task<Result> ImportAsync(
        ConnectionId connection,
        ImportRequest request,
        ChangeContext ctx,
        IRegistryQuickEditRouter? publish,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        var records = await db.DiscoveredItems.AsTracking()
            .Where(d => d.ConnectionId == connection.Value && request.NativeIds.Contains(d.NativeId))
            .ToListAsync(ct);

        if (records.Count == 0)
        {
            return Result.Success();
        }

        var servers = reader.QueryServers(new ServerQuery(ConnectionId: connection), new PageRequest(1000)).Items;
        var serverByNativeId = servers.ToDictionary(s => s.NativeId, StringComparer.Ordinal);

        var now = clock.GetUtcNow();
        var changes = new List<RegistryChange>();
        var idMap = new Dictionary<string, DeviceId>(StringComparer.Ordinal);

        // Pre-create IDs for all importing devices
        foreach (var r in records)
        {
            idMap[r.NativeId] = DeviceId.New();
        }

        // Sort records so parents are processed before children (topological ordering)
        var recordByNativeId = records.ToDictionary(r => r.NativeId, StringComparer.Ordinal);
        var orderedRecords = new List<DiscoveredItemRecord>();
        var visited = new HashSet<string>(StringComparer.Ordinal);

        void Visit(DiscoveredItemRecord item)
        {
            if (!visited.Add(item.NativeId)) return;
            if (item.ParentNativeId != null && recordByNativeId.TryGetValue(item.ParentNativeId, out var pItem))
            {
                Visit(pItem);
            }
            orderedRecords.Add(item);
        }

        foreach (var r in records)
        {
            Visit(r);
        }

        foreach (var r in orderedRecords)
        {
            if (!serverByNativeId.TryGetValue(r.ServerNativeId, out var server))
            {
                continue;
            }

            var devId = idMap[r.NativeId];
            var typeRef = new TypeRef(TypeId.FromTrusted(r.TypeId), SemVersion.Parse(r.TypeVersion).Value);
            var attrs = JsonSerializer.Deserialize<Dictionary<string, WpValue>>(r.VendorAttributes) ?? new();

            ImportOverrides? overrides = null;
            request.Overrides?.TryGetValue(r.NativeId, out overrides);

            DeviceId? parentId = null;
            if (r.ParentNativeId != null)
            {
                if (idMap.TryGetValue(r.ParentNativeId, out var pid))
                {
                    parentId = pid;
                }
                else
                {
                    var existingParent = reader.FindDeviceByNativeId(server.Id, r.ParentNativeId);
                    if (existingParent.TryGetValue(out var ep, out _))
                    {
                        parentId = ep.Id;
                    }
                }
            }

            // Location: overrides > parent's location > request.DefaultLocation > server's location
            LocationId locationId;
            if (overrides?.LocationId != null)
            {
                locationId = overrides.LocationId.Value;
            }
            else if (parentId != null)
            {
                var parentDev = reader.GetDevice(parentId.Value);
                if (parentDev.TryGetValue(out var pd, out _))
                {
                    locationId = pd.LocationId;
                }
                else
                {
                    var createdParent = changes.OfType<RegistryChange.UpsertDevice>().FirstOrDefault(u => u.Device.Id == parentId.Value);
                    locationId = createdParent != null ? createdParent.Device.LocationId : (request.DefaultLocation ?? server.LocationId);
                }
            }
            else
            {
                locationId = request.DefaultLocation ?? server.LocationId;
            }

            var device = new Device(
                devId,
                typeRef,
                server.Id,
                parentId,
                r.NativeId,
                overrides?.DisplayName,
                r.VendorName,
                locationId,
                overrides?.Tags ?? [],
                attrs,
                new Dictionary<CustomFieldId, WpValue>(),
                new HashSet<CapabilityId>(),
                null,
                Enabled: true,
                Maintenance: false,
                Orphaned: false,
                now,
                Version: 0);

            changes.Add(new RegistryChange.UpsertDevice(device));
            r.Status = "imported";
            r.LastSeen = now;
        }

        // Only now is it known where each device goes.
        var batch = new RegistryChangeBatch(changes);
        if (ctx.Actor is { } actor)
        {
            if (authorizer?.MayApply(actor, batch) == false)
            {
                return CommonErrors.Forbidden(PermissionCode.FromTrusted(RegistryEndpoints.EditPermission));
            }

            if (publish is not null && await publish.RefuseBatchAsync(batch, actor, ct) is { } refused)
            {
                return refused;
            }
        }

        var applyResult = await writer.ApplyAsync(batch, ctx, ct);
        if (!applyResult.IsSuccess)
        {
            return applyResult.Error;
        }

        // The devices are there: record who brought them before anything else can fail.
        if (publish is not null && ctx.Actor is { } importer && changes.Count > 0)
        {
            await publish.BatchAppliedAsync(batch, importer, ctx.Comment);
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // A reconciliation took an item off the list meanwhile. The devices are there, and the next one sets the status of the others.
        }

        return Result.Success();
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
