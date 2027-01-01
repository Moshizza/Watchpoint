using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;

namespace Watchpoint.Registry.Contracts;

/// <summary>
/// Root site entity representing the supervised deployment.
/// </summary>
/// <param name="Id">The unique site identifier.</param>
/// <param name="Name">Localized name.</param>
/// <param name="DefaultTimezone">Default IANA timezone string.</param>
/// <param name="Version">Optimistic concurrency row version.</param>
public sealed record Site(
    SiteId Id,
    LocalizedName Name,
    string DefaultTimezone,
    long Version)
{
    /// <summary>Gets the postal address, as text.</summary>
    public string? Address { get; init; }

    /// <summary>Gets where the site is, without an altitude; <see langword="null"/> when nobody has said it.</summary>
    public GeoPoint? Coordinates { get; init; }

    /// <summary>Gets how the product looks here, for everybody; <see langword="null"/> is the standard look.</summary>
    public SiteAppearance? Appearance { get; init; }
}

/// <summary>How the product looks at a site (spec REG §4).</summary>
/// <param name="Skin">The name of the skin, one of <see cref="Skins.Names"/> when it was chosen.</param>
public sealed record SiteAppearance(string Skin)
{
    /// <summary>
    /// Gets the colours of the site on top of the skin: <c>dark</c> and <c>light</c>, each with <c>#rrggbb</c> by a name of
    /// <see cref="SiteColours.Names"/>; <see langword="null"/> when there are none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? Colours { get; init; }
}

/// <summary>
/// Kind of location in the hierarchy.
/// </summary>
public enum LocationKind
{
    /// <summary>Site level.</summary>
    Site,
    /// <summary>Building.</summary>
    Building,
    /// <summary>Floor.</summary>
    Floor,
    /// <summary>Zone.</summary>
    Zone,
    /// <summary>Room.</summary>
    Room,
    /// <summary>Outdoor area.</summary>
    Outdoor
}

/// <summary>
/// Hierarchical location node.
/// </summary>
public sealed record Location(
    LocationId Id,
    LocationId? ParentId,
    LocalizedName Name,
    LocationKind Kind,
    string Path,
    int Depth,
    string? Tz,
    string? Address,
    string? Notes,
    int SortOrder,
    long Version)
{
    /// <summary>Gets the custom field values by definition; <see langword="null"/> in an <see cref="RegistryChange.UpsertLocation"/> leaves the location's as they are, a location read from the registry always has them.</summary>
    public IReadOnlyDictionary<CustomFieldId, WpValue>? CustomFields { get; init; }

    /// <summary>Gets the location's own coordinates, without an altitude; <see langword="null"/>: those of the nearest location around it that has some, then the site's.</summary>
    public GeoPoint? Coordinates { get; init; }
}

/// <summary>
/// Tag cardinality rule.
/// </summary>
public enum TagCardinality
{
    /// <summary>At most one tag from this family per target.</summary>
    ZeroOrOne,
    /// <summary>Any number of tags from this family per target.</summary>
    ZeroOrMore
}

/// <summary>
/// Tag family grouping related tags.
/// </summary>
public sealed record TagFamily(
    TagFamilyId Id,
    string Key,
    LocalizedName Name,
    string? Color,
    TagCardinality Cardinality,
    long Version);

/// <summary>
/// Tag entity assigned to entities.
/// </summary>
public sealed record Tag(
    TagId Id,
    TagFamilyId FamilyId,
    string Key,
    LocalizedName Name,
    string? Color,
    long Version);

/// <summary>
/// Server entity representing an integration server instance.
/// </summary>
public sealed record Server(
    ServerId Id,
    TypeRef Type,
    ConnectionId ConnectionId,
    ServerId? ParentId,
    string NativeId,
    LocalizedName? DisplayName,
    string VendorName,
    LocationId LocationId,
    IReadOnlyList<TagId> Tags,
    IReadOnlyDictionary<string, WpValue> CustomFields,
    bool Enabled,
    bool Maintenance,
    long Version);

/// <summary>
/// Position of a device and what it looks at (REG §4): every member is optional, latitude and longitude only together.
/// </summary>
/// <param name="Latitude">Degrees north, −90 to 90.</param>
/// <param name="Longitude">Degrees east, −180 to 180.</param>
/// <param name="Azimuth">The direction it faces, degrees clockwise from north, 0 to below 360.</param>
/// <param name="FieldOfView">The opening angle, degrees, above 0 to 360.</param>
/// <param name="Range">How far it reaches, metres, above 0 to 10,000.</param>
public sealed record DeviceGeometry(
    double? Latitude = null,
    double? Longitude = null,
    double? Azimuth = null,
    double? FieldOfView = null,
    double? Range = null);

/// <summary>
/// Device entity supervised in the system.
/// </summary>
public sealed record Device(
    DeviceId Id,
    TypeRef Type,
    ServerId ServerId,
    DeviceId? ParentId,
    string NativeId,
    LocalizedName? DisplayName,
    string VendorName,
    LocationId LocationId,
    IReadOnlyList<TagId> Tags,
    IReadOnlyDictionary<string, WpValue> Attributes,
    IReadOnlyDictionary<CustomFieldId, WpValue> CustomFields,
    IReadOnlySet<CapabilityId> UnsupportedCaps,
    DeviceGeometry? Geometry,
    bool Enabled,
    bool Maintenance,
    bool Orphaned,
    DateTimeOffset CreatedAt,
    long Version);

/// <summary>
/// Kind of semantic link between two devices (REG §4).
/// </summary>
public enum LinkKind
{
    /// <summary>A camera device views the target device.</summary>
    CameraViews,
    /// <summary>The source is a member of the target (e.g. a reader of a door).</summary>
    MemberOf,
    /// <summary>The source controls the target.</summary>
    Controls,
    /// <summary>The source powers the target.</summary>
    Powers,
    /// <summary>The source is part of the target.</summary>
    PartOf
}

/// <summary>
/// Direction filter for <see cref="IRegistryReader.GetLinks"/>.
/// </summary>
public enum LinkDirection
{
    /// <summary>Links where the device is the source and the target.</summary>
    Both,
    /// <summary>Links where the device is the source (<see cref="DeviceLink.From"/>).</summary>
    Outgoing,
    /// <summary>Links where the device is the target (<see cref="DeviceLink.To"/>).</summary>
    Incoming
}

/// <summary>
/// Directed semantic link between two devices (REG §4).
/// </summary>
public sealed record DeviceLink(
    LinkId Id,
    LinkKind Kind,
    DeviceId From,
    DeviceId To,
    long Version);

/// <summary>
/// Target entity type for custom field definitions.
/// </summary>
public enum CustomFieldTarget
{
    /// <summary>Custom field on device.</summary>
    Device,
    /// <summary>Custom field on server.</summary>
    Server,
    /// <summary>Custom field on location.</summary>
    Location
}

/// <summary>
/// Kind of the values of a custom field (REG §4). The member names are stored.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "The names of WpValueKind")]
public enum CustomFieldKind
{
    /// <summary>Text (<see cref="WpValueKind.String"/>), at most 1,000 characters.</summary>
    String,
    /// <summary>Whole number (<see cref="WpValueKind.Int"/>).</summary>
    Int,
    /// <summary>Decimal number (<see cref="WpValueKind.Decimal"/>).</summary>
    Decimal,
    /// <summary>Yes or no (<see cref="WpValueKind.Bool"/>).</summary>
    Bool,
    /// <summary>Calendar date without a time zone (<see cref="WpValueKind.String"/>, <c>yyyy-MM-dd</c>).</summary>
    Date,
    /// <summary>One of <see cref="CustomFieldDefinition.Options"/> (<see cref="WpValueKind.String"/>).</summary>
    Enum
}

/// <summary>
/// Definition of a custom field, for the whole site.
/// </summary>
/// <param name="Id">The definition id; the values of an object are stored under it.</param>
/// <param name="Target">What carries the field.</param>
/// <param name="Key">The key, unique per target; documents and the API name the field by it.</param>
/// <param name="Label">The name people see.</param>
/// <param name="Kind">The kind of the values.</param>
/// <param name="Required">Whether people must enter a value (checked when a device document is published, never by the registry: discovery goes on).</param>
/// <param name="Options">The choices of <see cref="CustomFieldKind.Enum"/>, in the order they are shown; empty for every other kind.</param>
/// <param name="Version">The row version.</param>
public sealed record CustomFieldDefinition(
    CustomFieldId Id,
    CustomFieldTarget Target,
    string Key,
    LocalizedName Label,
    CustomFieldKind Kind,
    bool Required,
    IReadOnlyList<string> Options,
    long Version);

/// <summary>
/// Filter criteria for querying servers.
/// </summary>
public sealed record ServerQuery(
    ConnectionId? ConnectionId = null,
    LocationId? LocationId = null,
    bool? Enabled = null,
    string? SearchText = null,
    IReadOnlySet<ServerId>? Within = null);

/// <summary>
/// Filter criteria for querying devices (REG §5). Every list filter matches any of its values, except
/// <see cref="TagsAll"/>, which needs all of them; the filters combine with AND.
/// </summary>
/// <param name="Servers">Only devices of these servers.</param>
/// <param name="LocationsSubtree">Only devices located in one of these locations or their descendants.</param>
/// <param name="Types">Only devices of these types or of types descending from them (<c>IsA</c>; exact match without a type catalog).</param>
/// <param name="Categories">Only devices whose type has one of these categories (needs the type catalog).</param>
/// <param name="Capabilities">Only devices whose type has one of these capabilities (needs the type catalog).</param>
/// <param name="TagsAll">Only devices carrying all of these tags.</param>
/// <param name="TagsAny">Only devices carrying at least one of these tags.</param>
/// <param name="Text">Case- and diacritic-insensitive contains on names, vendor name and native id.</param>
/// <param name="Enabled">Only devices with this enabled flag.</param>
/// <param name="Maintenance">Only devices with this maintenance flag.</param>
/// <param name="Orphaned">Only devices with this orphaned flag.</param>
/// <param name="Parent">Only direct children of this device.</param>
/// <param name="RootsOnly">Only devices without a parent.</param>
/// <param name="Within">Only these devices (the caller's visible set, RGT).</param>
/// <param name="Sort">Sort order; fields <c>name</c>, <c>type</c>, <c>location</c>, <c>createdAt</c>; default <c>name</c> ascending.</param>
/// <param name="Ids">Only these devices, for reading several by id.</param>
public sealed record DeviceQuery(
    IReadOnlyList<ServerId>? Servers = null,
    IReadOnlyList<LocationId>? LocationsSubtree = null,
    IReadOnlyList<TypeId>? Types = null,
    IReadOnlyList<Category>? Categories = null,
    IReadOnlyList<CapabilityId>? Capabilities = null,
    IReadOnlyList<TagId>? TagsAll = null,
    IReadOnlyList<TagId>? TagsAny = null,
    string? Text = null,
    bool? Enabled = null,
    bool? Maintenance = null,
    bool? Orphaned = null,
    DeviceId? Parent = null,
    bool RootsOnly = false,
    IReadOnlySet<DeviceId>? Within = null,
    SortSpec? Sort = null,
    IReadOnlyList<DeviceId>? Ids = null)
{
    /// <summary>The most ids one query names.</summary>
    public const int MaxIds = 100;

    /// <summary>The sort fields <see cref="Sort"/> accepts.</summary>
    public static readonly IReadOnlySet<string> SortFields =
        new HashSet<string>(["name", "type", "location", "createdAt"], StringComparer.Ordinal);

    /// <summary>The default sort order: name ascending.</summary>
    public static SortSpec DefaultSort { get; } = new([new SortField("name", false)]);
}

/// <summary>
/// Incremental device edit (REG §6; JSON Merge Patch at the API): omitted fields are left alone.
/// </summary>
/// <param name="Name">New name; <c>null</c> value clears the user override (the vendor name shows again).</param>
/// <param name="Location">New location.</param>
/// <param name="TagsSet">Replaces the whole tag list.</param>
/// <param name="TagsAdd">Tags to add (after <paramref name="TagsSet"/>, when both are given).</param>
/// <param name="TagsRemove">Tags to remove (after add).</param>
/// <param name="Enabled">New enabled flag.</param>
/// <param name="Maintenance">New maintenance flag.</param>
/// <param name="AttributesMerge">Attributes to set; a <see cref="WpValue.Null"/> value removes the attribute.</param>
/// <param name="CustomFieldsMerge">Custom field values to set, by the key of the definition; a <see cref="WpValue.Null"/> value removes the value.</param>
/// <param name="GeometryMerge">The members of the geometry to set; a <c>null</c> value clears the whole geometry.</param>
public sealed record DevicePatch(
    Optional<LocalizedName?> Name = default,
    Optional<LocationId> Location = default,
    Optional<IReadOnlyList<TagId>> TagsSet = default,
    IReadOnlyList<TagId>? TagsAdd = null,
    IReadOnlyList<TagId>? TagsRemove = null,
    Optional<bool> Enabled = default,
    Optional<bool> Maintenance = default,
    Optional<IReadOnlyDictionary<string, WpValue>> AttributesMerge = default,
    Optional<IReadOnlyDictionary<string, WpValue>> CustomFieldsMerge = default,
    Optional<DeviceGeometryPatch?> GeometryMerge = default);

/// <summary>Incremental edit of a <see cref="DeviceGeometry"/>: a member not specified is left alone, a <c>null</c> value clears it.</summary>
/// <param name="Latitude">New latitude.</param>
/// <param name="Longitude">New longitude.</param>
/// <param name="Azimuth">New azimuth.</param>
/// <param name="FieldOfView">New field of view.</param>
/// <param name="Range">New range.</param>
public sealed record DeviceGeometryPatch(
    Optional<double?> Latitude = default,
    Optional<double?> Longitude = default,
    Optional<double?> Azimuth = default,
    Optional<double?> FieldOfView = default,
    Optional<double?> Range = default)
{
    /// <summary>The geometry with this edit.</summary>
    /// <param name="current">The geometry before, or <see langword="null"/>.</param>
    /// <returns>The geometry after.</returns>
    public DeviceGeometry ApplyTo(DeviceGeometry? current)
    {
        return new DeviceGeometry(
            Of(Latitude, current?.Latitude),
            Of(Longitude, current?.Longitude),
            Of(Azimuth, current?.Azimuth),
            Of(FieldOfView, current?.FieldOfView),
            Of(Range, current?.Range));

        static double? Of(Optional<double?> member, double? was) => member.IsSpecified ? member.Value : was;
    }
}

/// <summary>
/// Enrichment of a device for streaming pipelines (REG §5, §7.2): the slowly-changing fields a consumer needs per
/// observation without querying the registry on every record. Cached by <see cref="IRegistryReader.GetEnrichment"/>
/// and invalidated per affected device when the location, tags or links of its subtree change.
/// </summary>
/// <param name="Id">The device id.</param>
/// <param name="DisplayNameDefault">The device's display name in the default culture (user override or vendor name).</param>
/// <param name="ServerId">The device's server.</param>
/// <param name="LocationId">The device's location.</param>
/// <param name="LocationPath">The location's path.</param>
/// <param name="LocationNames">The names of the location and its ancestors, default culture, root first.</param>
/// <param name="TagKeys">The keys of the device's tags.</param>
/// <param name="Type">The device's type.</param>
/// <param name="LinkedCameras">Devices linked to this one with <see cref="LinkKind.CameraViews"/> (the cameras viewing it).</param>
/// <param name="Enabled">Whether the device is enabled.</param>
/// <param name="Maintenance">Whether the device is in maintenance.</param>
public sealed record DeviceEnrichment(
    DeviceId Id,
    string DisplayNameDefault,
    ServerId ServerId,
    LocationId LocationId,
    string LocationPath,
    IReadOnlyList<string> LocationNames,
    IReadOnlyList<string> TagKeys,
    TypeRef Type,
    IReadOnlyList<DeviceId> LinkedCameras,
    bool Enabled,
    bool Maintenance);

/// <summary>
/// Discriminated union of atomic mutations in the registry (REG §6).
/// </summary>
public abstract record RegistryChange
{
    private RegistryChange() { }

    /// <summary>Update site configuration.</summary>
    public sealed record UpdateSite(Site Site, long? ExpectedVersion = null) : RegistryChange;

    /// <summary>Upsert a location node (Path/Depth are computed by the writer).</summary>
    public sealed record UpsertLocation(Location Location, long? ExpectedVersion = null) : RegistryChange;

    /// <summary>
    /// Delete a location node. A location with children or objects requires <paramref name="ReassignTo"/>
    /// (children and objects move there), else <c>registry.location.not_empty</c>; the root location cannot be
    /// deleted (<c>registry.location.root_immutable</c>).
    /// </summary>
    public sealed record DeleteLocation(LocationId Id, LocationId? ReassignTo = null, long? ExpectedVersion = null) : RegistryChange;

    /// <summary>Upsert a tag.</summary>
    public sealed record UpsertTag(Tag Tag, long? ExpectedVersion = null) : RegistryChange;
    /// <summary>Delete a tag.</summary>
    public sealed record DeleteTag(TagId Id) : RegistryChange;

    /// <summary>Upsert a tag family.</summary>
    public sealed record UpsertTagFamily(TagFamily Family, long? ExpectedVersion = null) : RegistryChange;
    /// <summary>Delete a tag family (additive to the spec sketch: no code references it yet).</summary>
    public sealed record DeleteTagFamily(TagFamilyId Id, long? ExpectedVersion = null) : RegistryChange;

    /// <summary>Upsert a server instance.</summary>
    public sealed record UpsertServer(Server Server, long? ExpectedVersion = null) : RegistryChange;

    /// <summary>
    /// Delete a server instance. <paramref name="DeleteDevices"/> <see langword="false"/> with devices still on the
    /// server fails with <c>registry.server.not_empty</c>; <see langword="true"/> cascades to its devices and their links.
    /// </summary>
    public sealed record DeleteServer(ServerId Id, bool DeleteDevices) : RegistryChange;

    /// <summary>Upsert a device instance.</summary>
    public sealed record UpsertDevice(Device Device, long? ExpectedVersion = null) : RegistryChange;
    /// <summary>Patch device properties (bulk edits).</summary>
    public sealed record PatchDevice(DeviceId Id, DevicePatch Patch, long? ExpectedVersion = null) : RegistryChange;

    /// <summary>
    /// Delete a device instance. <paramref name="DeleteChildren"/> <see langword="false"/> with child devices fails
    /// with <c>registry.device.has_children</c>; <see langword="true"/> cascades to the subtree. Links of deleted
    /// devices are deleted.
    /// </summary>
    public sealed record DeleteDevice(DeviceId Id, bool DeleteChildren) : RegistryChange;

    /// <summary>Upsert a device link.</summary>
    public sealed record UpsertLink(DeviceLink Link) : RegistryChange;
    /// <summary>Delete a device link.</summary>
    public sealed record DeleteLink(LinkId Id) : RegistryChange;

    /// <summary>Upsert a custom field definition.</summary>
    public sealed record UpsertCustomField(CustomFieldDefinition Definition, long? ExpectedVersion = null) : RegistryChange;
    /// <summary>Delete a custom field definition, and its values on every device in the same transaction.</summary>
    public sealed record DeleteCustomField(CustomFieldId Id, long? ExpectedVersion = null) : RegistryChange;
}

/// <summary>
/// Atomic batch of mutations.
/// </summary>
/// <param name="Changes">The list of mutations to apply atomically.</param>
public sealed record RegistryChangeBatch(IReadOnlyList<RegistryChange> Changes)
{
    /// <summary>The most changes a batch may have (REG §6); a draft holds no more than that (CFG §5).</summary>
    public const int MaxChanges = 10_000;
}

/// <summary>
/// Context metadata for a change batch execution (REG §6).
/// </summary>
/// <param name="Actor">The user who initiated the change, or <see langword="null"/> for a system-initiated change.</param>
/// <param name="Origin">
/// Where the change came from: <c>"api"</c>, <c>"integration:&lt;connectionId&gt;"</c>, <c>"seed"</c> or
/// <c>"publish:&lt;changeSetId&gt;"</c> (CFG §7, AUD §4 key on these values).
/// </param>
/// <param name="ChangeSet">The configuration change set this batch came from (CFG), when <paramref name="Origin"/> is a <c>publish:…</c> batch.</param>
/// <param name="Comment">Optional free-text audit comment.</param>
public sealed record ChangeContext(UserId? Actor, string Origin, ChangeSetId? ChangeSet = null, string? Comment = null);

/// <summary>
/// Event arguments for registry changed notification.
/// </summary>
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Follows .NET EventArgs naming pattern")]
public sealed class RegistryChangedEventArgs : EventArgs
{
    /// <summary>
    /// Initializes a new instance of <see cref="RegistryChangedEventArgs"/>.
    /// </summary>
    /// <param name="batch">The batch applied.</param>
    /// <param name="context">The change context.</param>
    public RegistryChangedEventArgs(RegistryChangeBatch batch, ChangeContext context)
    {
        Batch = batch;
        Context = context;
    }

    /// <summary>Gets the batch of changes applied.</summary>
    public RegistryChangeBatch Batch { get; }
    /// <summary>Gets the context in which changes were made.</summary>
    public ChangeContext Context { get; }
}
