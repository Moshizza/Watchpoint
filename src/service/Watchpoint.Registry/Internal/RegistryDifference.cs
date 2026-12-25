using System.Text.Json;
using System.Text.Json.Serialization;
using Watchpoint.Kernel.Ids;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Registry.Internal;

/// <summary>
/// Everything a batch wrote, by kind: what it named and what followed from it (REG §6 step 3, outbox column <c>touched</c>). The other nodes read these
/// rows again and nothing else.
/// </summary>
internal sealed record RegistryTouched
{
    /// <summary>Above this number another node reads everything again: it is not slower, and the row stays small.</summary>
    public const int Max = 2_000;

    public bool Site { get; init; }

    public IReadOnlyList<Guid> Locations { get; init; } = [];

    public IReadOnlyList<Guid> TagFamilies { get; init; } = [];

    public IReadOnlyList<Guid> Tags { get; init; } = [];

    public IReadOnlyList<Guid> Servers { get; init; } = [];

    public IReadOnlyList<Guid> Devices { get; init; } = [];

    public IReadOnlyList<Guid> Links { get; init; } = [];

    public IReadOnlyList<Guid> CustomFields { get; init; } = [];

    [JsonIgnore]
    public int Count => Locations.Count + TagFamilies.Count + Tags.Count + Servers.Count + Devices.Count + Links.Count + CustomFields.Count;

    /// <summary>All of them together; an entity written twice counts once.</summary>
    public static RegistryTouched Union(IReadOnlyCollection<RegistryTouched> parts)
    {
        IReadOnlyList<Guid> All(Func<RegistryTouched, IReadOnlyList<Guid>> of) => [.. parts.SelectMany(of).Distinct()];
        return new RegistryTouched
        {
            Site = parts.Any(p => p.Site),
            Locations = All(p => p.Locations),
            TagFamilies = All(p => p.TagFamilies),
            Tags = All(p => p.Tags),
            Servers = All(p => p.Servers),
            Devices = All(p => p.Devices),
            Links = All(p => p.Links),
            CustomFields = All(p => p.CustomFields),
        };
    }

    /// <summary>The value of the column, or <see langword="null"/> (read everything) above <see cref="Max"/>.</summary>
    public string? ToColumn(JsonSerializerOptions json) => Count > Max ? null : JsonSerializer.Serialize(this, json);
}

/// <summary>What is different between two snapshots. An entity that did not change is the same instance in both.</summary>
internal static class RegistryDifference
{
    /// <summary>The ids of everything that is different.</summary>
    public static RegistryTouched Touched(RegistrySnapshot before, RegistrySnapshot after) => new()
    {
        Site = !ReferenceEquals(before.Site, after.Site),
        Locations = Ids(before.Locations, after.Locations, id => id.Value),
        TagFamilies = Ids(before.TagFamilies, after.TagFamilies, id => id.Value),
        Tags = Ids(before.Tags, after.Tags, id => id.Value),
        Servers = Ids(before.Servers, after.Servers, id => id.Value),
        Devices = Ids(before.Devices, after.Devices, id => id.Value),
        Links = ReferenceEquals(before.Links, after.Links) ? [] : Ids(ById(before.Links), ById(after.Links), id => id.Value),
        CustomFields = Ids(before.CustomFields, after.CustomFields, id => id.Value),
    };

    /// <summary>
    /// The difference as the batch that would have made it, for whoever listens to <see cref="IRegistryReader.Changed"/>. Every entity is named,
    /// also what only followed from a change.
    /// </summary>
    public static IReadOnlyList<RegistryChange> Changes(RegistrySnapshot before, RegistrySnapshot after)
    {
        var changes = new List<RegistryChange>();
        if (!ReferenceEquals(before.Site, after.Site))
        {
            changes.Add(new RegistryChange.UpdateSite(after.Site));
        }

        changes.AddRange(Upserted(before.CustomFields, after.CustomFields).Select(f => new RegistryChange.UpsertCustomField(f)));
        changes.AddRange(Upserted(before.TagFamilies, after.TagFamilies).Select(f => new RegistryChange.UpsertTagFamily(f)));
        changes.AddRange(Upserted(before.Tags, after.Tags).Select(t => new RegistryChange.UpsertTag(t)));
        changes.AddRange(Upserted(before.Locations, after.Locations).OrderBy(l => l.Depth).Select(l => new RegistryChange.UpsertLocation(l)));
        changes.AddRange(Upserted(before.Servers, after.Servers).Select(s => new RegistryChange.UpsertServer(s)));
        changes.AddRange(Upserted(before.Devices, after.Devices).Select(d => new RegistryChange.UpsertDevice(d)));

        if (!ReferenceEquals(before.Links, after.Links))
        {
            var (then, now) = (ById(before.Links), ById(after.Links));
            changes.AddRange(Upserted(then, now).Select(l => new RegistryChange.UpsertLink(l)));
            changes.AddRange(Removed(then, now).Select(id => new RegistryChange.DeleteLink(id)));
        }

        changes.AddRange(Removed(before.Devices, after.Devices).Select(id => new RegistryChange.DeleteDevice(id, DeleteChildren: true)));
        changes.AddRange(Removed(before.Servers, after.Servers).Select(id => new RegistryChange.DeleteServer(id, DeleteDevices: true)));
        changes.AddRange(Removed(before.Tags, after.Tags).Select(id => new RegistryChange.DeleteTag(id)));
        changes.AddRange(Removed(before.TagFamilies, after.TagFamilies).Select(id => new RegistryChange.DeleteTagFamily(id)));
        changes.AddRange(Removed(before.CustomFields, after.CustomFields).Select(id => new RegistryChange.DeleteCustomField(id)));
        changes.AddRange(Removed(before.Locations, after.Locations).Select(id => new RegistryChange.DeleteLocation(id)));
        return changes;
    }

    private static Dictionary<LinkId, DeviceLink> ById(IReadOnlyList<DeviceLink> links) => links.ToDictionary(l => l.Id);

    private static List<Guid> Ids<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> before, IReadOnlyDictionary<TKey, TValue> after, Func<TKey, Guid> value)
        where TKey : notnull
        where TValue : class =>
        [.. after.Where(e => !Same(before, e)).Select(e => value(e.Key)), .. Removed(before, after).Select(value)];

    private static IEnumerable<TValue> Upserted<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> before, IReadOnlyDictionary<TKey, TValue> after)
        where TKey : notnull
        where TValue : class =>
        after.Where(e => !Same(before, e)).Select(e => e.Value);

    private static IEnumerable<TKey> Removed<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> before, IReadOnlyDictionary<TKey, TValue> after)
        where TKey : notnull =>
        before.Keys.Where(id => !after.ContainsKey(id));

    private static bool Same<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> before, KeyValuePair<TKey, TValue> now)
        where TKey : notnull
        where TValue : class =>
        before.TryGetValue(now.Key, out var old) && ReferenceEquals(old, now.Value);
}
