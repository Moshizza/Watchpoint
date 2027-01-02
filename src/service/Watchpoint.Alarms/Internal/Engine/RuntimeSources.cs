using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Api.Contracts;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.Alarms.Internal.Engine;

/// <summary>The registry and the type catalogue as the facts the rule scopes are matched against (spec ALM §4.3).</summary>
internal sealed class RegistryDeviceFactsSource(IRegistryReader registry, ITypeCatalog catalog) : IDeviceFactsSource
{
    private volatile Tuple<long, ILookup<int, DeviceId>>? _partitions;

    public long Revision => registry.Revision;

    public DeviceFacts? Find(DeviceId id)
    {
        if (!registry.GetDevice(id).TryGetValue(out var device, out _) || !catalog.Get(device.Type).TryGetValue(out var type, out _))
        {
            return null;
        }

        var locations = new List<LocationId> { device.LocationId };
        locations.AddRange(registry.GetAncestors(device.LocationId).Select(l => l.Id));
        return new DeviceFacts(id, [.. type.Lineage.Select(t => t.Id)], type.Category, locations, device.ServerId, new HashSet<TagId>(device.Tags), device.Enabled,
            device.Maintenance, device.DisplayName?.Default ?? device.VendorName);
    }

    /// <inheritdoc/>
    /// <remarks>Read once for all partitions: they ask one after the other when a rule is new.</remarks>
    public IReadOnlyList<DeviceId> InPartition(int partition)
    {
        var revision = registry.Revision;
        if (_partitions is not { } known || known.Item1 != revision)
        {
            _partitions = known = Tuple.Create(revision, Devices().Select(d => d.Id).ToLookup(Partitioning.Of));
        }

        return [.. known.Item2[partition]];
    }

    public IEnumerable<DeviceFacts> All()
    {
        foreach (var device in Devices())
        {
            if (Find(device.Id) is { } facts)
            {
                yield return facts;
            }
        }
    }

    private IEnumerable<Device> Devices()
    {
        string? cursor = null;
        do
        {
            var page = registry.QueryDevices(new DeviceQuery(), new PageRequest(PageRequest.MaxLimit, cursor));
            foreach (var device in page.Items)
            {
                yield return device;
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);
    }
}

/// <summary>
/// A device as expression variable <c>device</c> (EXP §4.5). From the state: <c>&lt;cap&gt;.&lt;prop&gt;</c> members, <c>health.*</c>, <c>quality()</c>,
/// <c>changedAgo()</c> and <c>overall</c>, the state summary STA computed (<c>"alarm"</c>, <c>"normalActive"</c>…, the names of the standard library). From the
/// registry and the type catalogue, also while there is no state yet: <c>tags</c>, <c>location</c>, <c>type</c>, <c>isA()</c>, <c>name</c>, <c>attributes.*</c>,
/// <c>maintenance</c> and <c>enabled</c>.
/// </summary>
/// <param name="state">The state.</param>
/// <param name="device">The device.</param>
/// <param name="registry">The registry.</param>
/// <param name="catalog">The type catalogue.</param>
/// <param name="at">The time of the evaluation.</param>
/// <param name="hide">Takes personal data out of the values; <see langword="null"/>: all of them are known.</param>
internal sealed class DeviceStateObject(DeviceState? state, Device? device, IRegistryReader registry, ITypeCatalog catalog, DateTimeOffset at, PersonalData? hide = null) : IExprObject
{
    private const string AttributePrefix = "attributes.";

    public bool TryGetMember(string name, out WpValue value)
    {
        var known = (state is null ? null : OfState(state, name)) ?? (device is null ? null : OfRegistry(device, name));
        value = known ?? WpValue.Null;
        return known is not null;
    }

    /// <summary>Whether a value is known, or the type has the capability (EXP §4.4); a type that is gone from the catalogue has none.</summary>
    /// <param name="name">The member or the capability.</param>
    /// <returns>Whether it is there.</returns>
    public bool HasMember(string name) =>
        (TryGetMember(name, out var v) && v.Kind != WpValueKind.Null)
        || ((device?.Type ?? state?.Type) is { } type && catalog.Get(type).TryGetValue(out var definition, out _) && definition.Capabilities.Keys.Any(c => c.Value == name));

    public bool TryCallMethod(string name, IReadOnlyList<WpValue> arguments, out WpValue result)
    {
        result = WpValue.Null;
        if (arguments is not [{ Kind: WpValueKind.String } argument])
        {
            return false;
        }

        switch (name)
        {
            case "isA":
                // Without its type nothing is known; a type that is gone from the catalogue still is itself.
                if ((device?.Type ?? state?.Type) is { } type)
                {
                    result = WpValue.Bool(type.Id.Value == argument.AsString()
                        || (catalog.Get(type).TryGetValue(out var definition, out _) && definition.Lineage.Any(t => t.Id.Value == argument.AsString())));
                }

                return true;
            case "quality":
                if (Property(argument.AsString()) is { } property)
                {
                    result = WpValue.String((state!.ServerUnavailable ? Quality.Stale : property.Quality).ToString().ToLowerInvariant());
                }

                return true;
            case "changedAgo":
                if (Property(argument.AsString())?.ReceivedTime is { } changed)
                {
                    result = WpValue.Duration(at > changed ? at - changed : TimeSpan.Zero);
                }

                return true;
            default:
                return false;
        }
    }

    private WpValue? OfState(DeviceState state, string name) => name switch
    {
        "overall" => WpValue.String(System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(state.Summary.State.ToString())),
        "health.connectivity" => WpValue.String(state.Health.Connectivity.ToString().ToLowerInvariant()),
        "health.faults" => WpValue.List([.. state.Health.Faults.Select(WpValue.String)]),
        _ => PropertyPath.Parse(name).TryGetValue(out var path, out _) && state.Properties.TryGetValue(path, out var property) ? property.Value.Without(hide, state.Type, path) : null,
    };

    private WpValue? OfRegistry(Device device, string name) => name switch
    {
        "tags" => WpValue.List([.. registry.GetEnrichment(device.Id).TagKeys.Select(WpValue.String)]),
        "location" => WpValue.List([.. registry.GetAncestors(device.LocationId).Select(l => l.Id).Append(device.LocationId).Select(l => WpValue.String(l.Value.ToString("D")))]),
        "type" => WpValue.String(device.Type.Id.Value),
        "name" => WpValue.String(device.DisplayName?.Default ?? device.VendorName),
        "maintenance" => WpValue.Bool(device.Maintenance),
        "enabled" => WpValue.Bool(device.Enabled),
        _ => name.StartsWith(AttributePrefix, StringComparison.Ordinal) && device.Attributes.TryGetValue(name[AttributePrefix.Length..], out var attribute) ? attribute : null,
    };

    private PropertyState? Property(string name) =>
        state is not null && PropertyPath.Parse(name).TryGetValue(out var path, out _) ? state.Properties.GetValueOrDefault(path) : null;
}

/// <summary>Devices for expressions, from the state reader and the registry, and the linked state function over the registry links.</summary>
/// <param name="states">The live state.</param>
/// <param name="registry">The registry.</param>
/// <param name="catalog">The type catalogue.</param>
/// <param name="personal">What is personal.</param>
/// <param name="visible">The devices that give values; <see langword="null"/>: all, as for a rule.</param>
/// <param name="personalDataOf">The devices whose personal data is known; <see langword="null"/>: of all, as for a rule.</param>
internal sealed class StateDeviceSource(IStateReader states, IRegistryReader registry, ITypeCatalog catalog, PersonalData personal, IVisibleScope? visible, IVisibleScope? personalDataOf) : IAlarmDeviceSource
{
    public StateDeviceSource(IStateReader states, IRegistryReader registry, ITypeCatalog catalog, PersonalData personal)
        : this(states, registry, catalog, personal, null, null)
    {
    }

    /// <inheritdoc/>
    public IAlarmDeviceSource SeenBy(IVisibleScope visible, IVisibleScope personalDataOf) => new StateDeviceSource(states, registry, catalog, personal, visible, personalDataOf);

    public IExprObject? Find(DeviceId id, DateTimeOffset at)
    {
        var state = states.Get(id.Value).TryGetValue(out var known, out _) ? known : null;
        var device = registry.GetDevice(id).TryGetValue(out var registered, out _) ? registered : null;
        return state is null && device is null ? null : new DeviceStateObject(state, device, registry, catalog, at, Hide(id));
    }

    /// <inheritdoc/>
    public bool IsServerUnavailable(DeviceId device) => states.Get(device.Value).TryGetValue(out var state, out _) && state.ServerUnavailable;

    /// <inheritdoc/>
    public DeviceCondition? Now(DeviceId device) => states.Get(device.Value).TryGetValue(out var state, out _) && state.UpdatedAt != default
        ? new DeviceCondition(state.Health.Connectivity, state.Health.Faults, state.Health.Since, state.UpdatedAt)
        : null;

    public IReadOnlyList<WpValue> LinkedState(DeviceId device, string linkKind, string propertyPath)
    {
        if (!Enum.TryParse<LinkKind>(linkKind, ignoreCase: true, out var kind) || !PropertyPath.Parse(propertyPath).TryGetValue(out var path, out _))
        {
            return [];
        }

        // memberOf is followed in both directions (a zone is a member of an area, an area has zones); other kinds from the source outwards.
        var direction = kind == LinkKind.MemberOf ? LinkDirection.Both : LinkDirection.Outgoing;
        var values = new List<WpValue>();
        foreach (var link in registry.GetLinks(device, kind, direction))
        {
            var other = link.From == device ? link.To : link.From;
            if (IsIn(visible, other) && states.Get(other.Value).TryGetValue(out var state, out _) && state.Properties.TryGetValue(path, out var property) && property.Value.Without(Hide(other), state.Type, path) is { IsNull: false } value)
            {
                values.Add(value);
            }
        }

        return values;
    }

    private static bool IsIn(IVisibleScope? scope, DeviceId device) => scope is null || scope.IsEverything || scope.Devices?.Contains(device) == true;

    private PersonalData? Hide(DeviceId device) => IsIn(personalDataOf, device) ? null : personal;
}

/// <summary>Values of properties without their personal data.</summary>
internal static class HiddenValues
{
    public static WpValue? Without(this WpValue? value, PersonalData? hide, TypeRef type, PropertyPath path) => value is { } known && hide is not null ? hide.Remove(type, path, known) : value;
}
