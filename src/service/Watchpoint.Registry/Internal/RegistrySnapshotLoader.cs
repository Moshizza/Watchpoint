using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Watchpoint.Registry.Internal.Storage;

namespace Watchpoint.Registry.Internal;

/// <summary>
/// Builds the in-memory <see cref="RegistrySnapshot"/> from the persisted registry (REG §7.1).
/// </summary>
internal static class RegistrySnapshotLoader
{
    /// <summary>
    /// Loads the snapshot. Without a site row the site is the default site with <paramref name="configuredSiteId"/>;
    /// the row is written with that id by the first <c>UpdateSite</c> (dev seed or API). A stored row with another id
    /// wins and is reported once (event 1504): the stored id is what the installation's data refers to, and a node's
    /// settings file must not rewrite the shared database.
    /// </summary>
    /// <param name="db">The registry context.</param>
    /// <param name="configuredSiteId">The site id of the node settings (<c>Site:Id</c>, HST §4).</param>
    /// <param name="logger">The logger for the mismatch warning.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The snapshot.</returns>
    public static async Task<RegistrySnapshot> LoadAsync(RegistryDbContext db, SiteId configuredSiteId, ILogger logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(logger);

        var customFields = (await db.CustomFields.AsNoTracking().ToListAsync(ct).ConfigureAwait(false)).ToDictionary(r => CustomFieldId.From(r.Id), Map);
        return new RegistrySnapshot(
            await ReadRevisionAsync(db, ct).ConfigureAwait(false),
            await ReadSiteAsync(db, configuredSiteId, logger, ct).ConfigureAwait(false),
            (await db.Locations.AsNoTracking().ToListAsync(ct).ConfigureAwait(false)).ToDictionary(r => LocationId.From(r.Id), r => Map(r, customFields)),
            (await db.TagFamilies.AsNoTracking().ToListAsync(ct).ConfigureAwait(false)).ToDictionary(r => TagFamilyId.From(r.Id), Map),
            (await db.Tags.AsNoTracking().ToListAsync(ct).ConfigureAwait(false)).ToDictionary(r => TagId.From(r.Id), Map),
            (await db.Servers.AsNoTracking().ToListAsync(ct).ConfigureAwait(false)).ToDictionary(r => ServerId.From(r.Id), Map),
            (await db.Devices.AsNoTracking().ToListAsync(ct).ConfigureAwait(false)).ToDictionary(r => DeviceId.From(r.Id), r => Map(r, customFields)),
            (await db.DeviceLinks.AsNoTracking().ToListAsync(ct).ConfigureAwait(false)).ConvertAll(Map),
            customFields);
    }

    /// <summary>
    /// Brings a snapshot to the revision of the database (REG §7.1): reads only the rows the journal names, or everything when the journal does not
    /// reach that far. The caller holds the revision row or reads in one repeatable-read transaction.
    /// </summary>
    /// <param name="db">The registry context.</param>
    /// <param name="before">The snapshot of this node.</param>
    /// <param name="revision">The revision of the database.</param>
    /// <param name="logger">The logger for the site warning.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The snapshot; an entity that did not change is the same instance as before.</returns>
    public static async Task<(RegistrySnapshot Snapshot, bool Everything)> CatchUpAsync(RegistryDbContext db, RegistrySnapshot before, long revision, ILogger logger,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(before);

        if (await RegistryOutbox.ReadTouchedAsync(db, before.Revision, revision, ct).ConfigureAwait(false) is { } touched)
        {
            return (await ReadTouchedAsync(db, before, revision, touched, logger, ct).ConfigureAwait(false), false);
        }

        var loaded = await LoadAsync(db, before.Site.Id, logger, ct).ConfigureAwait(false);

        // A revision that went back is another database content (a restore): the versions of before say nothing.
        return (revision > before.Revision ? KeepUnchanged(loaded, before) : loaded, true);
    }

    private static async Task<RegistrySnapshot> ReadTouchedAsync(RegistryDbContext db, RegistrySnapshot before, long revision, RegistryTouched touched, ILogger logger,
        CancellationToken ct)
    {
        // The definitions first: they decide which values mean something.
        var fieldRows = touched.CustomFields.Count == 0 ? [] : await db.CustomFields.AsNoTracking().Where(r => touched.CustomFields.Contains(r.Id)).ToListAsync(ct).ConfigureAwait(false);
        var customFields = Replace(before.CustomFields, touched.CustomFields.Select(CustomFieldId.From), fieldRows.Select(Map), f => f.Id);

        var locationRows = touched.Locations.Count == 0 ? [] : await db.Locations.AsNoTracking().Where(r => touched.Locations.Contains(r.Id)).ToListAsync(ct).ConfigureAwait(false);
        var familyRows = touched.TagFamilies.Count == 0 ? [] : await db.TagFamilies.AsNoTracking().Where(r => touched.TagFamilies.Contains(r.Id)).ToListAsync(ct).ConfigureAwait(false);
        var tagRows = touched.Tags.Count == 0 ? [] : await db.Tags.AsNoTracking().Where(r => touched.Tags.Contains(r.Id)).ToListAsync(ct).ConfigureAwait(false);
        var serverRows = touched.Servers.Count == 0 ? [] : await db.Servers.AsNoTracking().Where(r => touched.Servers.Contains(r.Id)).ToListAsync(ct).ConfigureAwait(false);
        var deviceRows = touched.Devices.Count == 0 ? [] : await db.Devices.AsNoTracking().Where(r => touched.Devices.Contains(r.Id)).ToListAsync(ct).ConfigureAwait(false);
        var linkRows = touched.Links.Count == 0 ? [] : await db.DeviceLinks.AsNoTracking().Where(r => touched.Links.Contains(r.Id)).ToListAsync(ct).ConfigureAwait(false);
        var goneLinks = touched.Links.Select(LinkId.From).ToHashSet();

        return new RegistrySnapshot(
            revision,
            touched.Site ? await ReadSiteAsync(db, before.Site.Id, logger, ct).ConfigureAwait(false) : before.Site,
            Replace(before.Locations, touched.Locations.Select(LocationId.From), locationRows.Select(r => Map(r, customFields)), l => l.Id),
            Replace(before.TagFamilies, touched.TagFamilies.Select(TagFamilyId.From), familyRows.Select(Map), f => f.Id),
            Replace(before.Tags, touched.Tags.Select(TagId.From), tagRows.Select(Map), t => t.Id),
            Replace(before.Servers, touched.Servers.Select(ServerId.From), serverRows.Select(Map), s => s.Id),
            Replace(before.Devices, touched.Devices.Select(DeviceId.From), deviceRows.Select(r => Map(r, customFields)), d => d.Id),
            goneLinks.Count == 0 ? before.Links : [.. before.Links.Where(l => !goneLinks.Contains(l.Id)), .. linkRows.Select(Map)],
            customFields);
    }

    /// <summary>The entities of before without the touched ones, then the touched ones that still exist.</summary>
    private static Dictionary<TKey, TValue> Replace<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> before, IEnumerable<TKey> touched, IEnumerable<TValue> read,
        Func<TValue, TKey> idOf)
        where TKey : notnull
    {
        var result = new Dictionary<TKey, TValue>(before);
        foreach (var id in touched)
        {
            result.Remove(id);
        }

        foreach (var value in read)
        {
            result[idOf(value)] = value;
        }

        return result;
    }

    /// <summary>Takes the instance of before for whatever kept its version: what is left over is what changed.</summary>
    private static RegistrySnapshot KeepUnchanged(RegistrySnapshot loaded, RegistrySnapshot before)
    {
        static Dictionary<TKey, TValue> Keep<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> now, IReadOnlyDictionary<TKey, TValue> then, Func<TValue, TValue, bool> same)
            where TKey : notnull =>
            now.ToDictionary(e => e.Key, e => then.TryGetValue(e.Key, out var old) && same(old, e.Value) ? old : e.Value);

        var links = before.Links.ToDictionary(l => l.Id);
        return new RegistrySnapshot(
            loaded.Revision,
            loaded.Site.Id == before.Site.Id && loaded.Site.Version == before.Site.Version ? before.Site : loaded.Site,

            // A move rewrites the paths below it.
            Keep(loaded.Locations, before.Locations, (a, b) => a.Version == b.Version && a.Path == b.Path && a.Depth == b.Depth),
            Keep(loaded.TagFamilies, before.TagFamilies, (a, b) => a.Version == b.Version),
            Keep(loaded.Tags, before.Tags, (a, b) => a.Version == b.Version),
            Keep(loaded.Servers, before.Servers, (a, b) => a.Version == b.Version),
            Keep(loaded.Devices, before.Devices, (a, b) => a.Version == b.Version),
            loaded.Links.Select(l => links.TryGetValue(l.Id, out var old) && old.Version == l.Version ? old : l).ToList(),
            Keep(loaded.CustomFields, before.CustomFields, (a, b) => a.Version == b.Version));
    }

    private static async Task<long> ReadRevisionAsync(RegistryDbContext db, CancellationToken ct) =>
        (await db.Revision.AsNoTracking().FirstOrDefaultAsync(ct).ConfigureAwait(false))?.Value ?? 0;

    private static async Task<Site> ReadSiteAsync(RegistryDbContext db, SiteId configuredSiteId, ILogger logger, CancellationToken ct)
    {
        var siteRecord = await db.Sites.AsNoTracking().FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (siteRecord == null)
        {
            return new Site(configuredSiteId, new LocalizedName("Default Site", new Dictionary<string, string>()), "UTC", 0);
        }

        var storedSiteId = SiteId.From(siteRecord.Id);
        if (storedSiteId != configuredSiteId)
        {
            RegistryLog.SiteIdMismatch(logger, storedSiteId.Value, configuredSiteId.Value);
        }

        return new Site(storedSiteId, Name(siteRecord.NameDefault, siteRecord.NameTranslations), siteRecord.DefaultTimezone, siteRecord.RowVersion)
        {
            Address = siteRecord.Address,
            Coordinates = Point(siteRecord.GeoLat, siteRecord.GeoLon),
            Appearance = RegistryAppearance.Read(siteRecord.Appearance, siteRecord.Colours),
        };
    }

    private static LocalizedName Name(string text, string translations) =>
        new(text, JsonSerializer.Deserialize<Dictionary<string, string>>(translations) ?? []);

    private static GeoPoint? Point(double? latitude, double? longitude) => latitude is { } lat && longitude is { } lon ? new GeoPoint(lat, lon, null) : null;

    // A value whose definition is gone (deleted before its values went with it) means nothing any more.
    private static Dictionary<CustomFieldId, WpValue> Values(string? json, IReadOnlyDictionary<CustomFieldId, CustomFieldDefinition> customFields) =>
        (json is null ? null : JsonSerializer.Deserialize<Dictionary<string, WpValue>>(json))?
            .Select(v => KeyValuePair.Create(CustomFieldId.From(Guid.Parse(v.Key)), v.Value))
            .Where(v => customFields.ContainsKey(v.Key))
            .ToDictionary() ?? [];

    private static CustomFieldDefinition Map(CustomFieldRecord r) => new(
        CustomFieldId.From(r.Id),
        Enum.Parse<CustomFieldTarget>(r.Target),
        r.Key,
        JsonSerializer.Deserialize<LocalizedName>(r.Label)!,
        Enum.TryParse<CustomFieldKind>(r.Kind, out var kind) ? kind : CustomFieldKind.String,
        r.Required,
        r.Options != null ? JsonSerializer.Deserialize<List<string>>(r.Options)! : [],
        r.RowVersion);

    private static Location Map(LocationRecord r, IReadOnlyDictionary<CustomFieldId, CustomFieldDefinition> customFields) =>
        new(
            LocationId.From(r.Id),
            r.ParentId.HasValue ? LocationId.From(r.ParentId.Value) : null,
            Name(r.NameDefault, r.NameTranslations),
            Enum.Parse<LocationKind>(r.Kind),
            r.Path,
            r.Depth,
            r.Tz,
            r.Address,
            r.Notes,
            r.SortOrder,
            r.RowVersion)
        { CustomFields = Values(r.CustomFields, customFields), Coordinates = Point(r.GeoLat, r.GeoLon) };

    private static TagFamily Map(TagFamilyRecord r) =>
        new(TagFamilyId.From(r.Id), r.Key, Name(r.NameDefault, r.NameTranslations), r.Color, Enum.Parse<TagCardinality>(r.Cardinality), r.RowVersion);

    private static Tag Map(TagRecord r) =>
        new(TagId.From(r.Id), TagFamilyId.From(r.FamilyId), r.Key, Name(r.NameDefault, r.NameTranslations), r.Color, r.RowVersion);

    private static Server Map(ServerRecord r) => new(
        ServerId.From(r.Id),
        new TypeRef(TypeId.FromTrusted(r.TypeId), SemVersion.Parse(r.TypeVersion).Value),
        ConnectionId.From(r.ConnectionId),
        r.ParentId.HasValue ? ServerId.From(r.ParentId.Value) : null,
        r.NativeId,
        r.DisplayName != null ? JsonSerializer.Deserialize<LocalizedName>(r.DisplayName) : null,
        r.VendorName,
        LocationId.From(r.LocationId),
        r.Tags.Select(TagId.From).ToList(),
        JsonSerializer.Deserialize<Dictionary<string, WpValue>>(r.CustomFields) ?? [],
        r.Enabled,
        r.Maintenance,
        r.RowVersion);

    private static Device Map(DeviceRecord r, IReadOnlyDictionary<CustomFieldId, CustomFieldDefinition> customFields) => new(
        DeviceId.From(r.Id),
        new TypeRef(TypeId.FromTrusted(r.TypeId), SemVersion.Parse(r.TypeVersion).Value),
        ServerId.From(r.ServerId),
        r.ParentId.HasValue ? DeviceId.From(r.ParentId.Value) : null,
        r.NativeId,
        r.DisplayName != null ? JsonSerializer.Deserialize<LocalizedName>(r.DisplayName) : null,
        r.VendorName,
        LocationId.From(r.LocationId),
        r.Tags.Select(TagId.From).ToList(),
        JsonSerializer.Deserialize<Dictionary<string, WpValue>>(r.Attributes) ?? [],
        Values(r.CustomFields, customFields),
        r.UnsupportedCaps.Select(CapabilityId.FromTrusted).ToHashSet(),
        r.Geometry != null ? DeviceGeometries.Read(r.Geometry) : null,
        r.Enabled,
        r.Maintenance,
        r.Orphaned,
        r.CreatedAt,
        r.RowVersion);

    private static DeviceLink Map(DeviceLinkRecord r) =>
        new(LinkId.From(r.Id), Enum.Parse<LinkKind>(r.Kind), DeviceId.From(r.FromId), DeviceId.From(r.ToId), r.RowVersion);
}
