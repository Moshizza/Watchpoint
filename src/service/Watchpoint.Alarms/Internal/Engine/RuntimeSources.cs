using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.Alarms.Internal.Engine;

/// <summary>The registry and the type catalogue as the facts the rule scopes are matched against (spec ALM §4.3).</summary>
internal sealed class RegistryDeviceFactsSource(IRegistryReader registry, ITypeCatalog catalog) : IDeviceFactsSource
{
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

    public IEnumerable<DeviceFacts> All()
    {
        string? cursor = null;
        do
        {
            var page = registry.QueryDevices(new DeviceQuery(), new PageRequest(PageRequest.MaxLimit, cursor));
            foreach (var device in page.Items)
            {
                if (Find(device.Id) is { } facts)
                {
                    yield return facts;
                }
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);
    }
}

/// <summary>
/// The current state of a device as expression variable <c>device</c>: <c>&lt;cap&gt;.&lt;prop&gt;</c> members, <c>health.*</c> and
/// <c>overall</c>, the state summary STA computed (EXP §4: <c>"alarm"</c>, <c>"normalActive"</c>…, the names of the standard library).
/// </summary>
internal sealed class DeviceStateObject(DeviceState state) : IExprObject
{
    public bool TryGetMember(string name, out WpValue value)
    {
        if (name == "overall")
        {
            value = WpValue.String(System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(state.Summary.State.ToString()));
            return true;
        }

        if (name == "health.connectivity")
        {
            value = WpValue.String(state.Health.Connectivity.ToString().ToLowerInvariant());
            return true;
        }

        if (name == "health.faults")
        {
            value = WpValue.List([.. state.Health.Faults.Select(WpValue.String)]);
            return true;
        }

        if (PropertyPath.Parse(name).TryGetValue(out var path, out _) && state.Properties.TryGetValue(path, out var property) && property.Value is { } v)
        {
            value = v;
            return true;
        }

        value = WpValue.Null;
        return false;
    }

    public bool HasMember(string name) => TryGetMember(name, out var v) && v.Kind != WpValueKind.Null;

    public bool TryCallMethod(string name, IReadOnlyList<WpValue> arguments, out WpValue result)
    {
        result = WpValue.Null;
        return false;
    }
}

/// <summary>Device state for expressions, from the state reader, and the linked state function over the registry links.</summary>
internal sealed class StateDeviceSource(IStateReader states, IRegistryReader registry) : IAlarmDeviceSource
{
    public IExprObject? Find(DeviceId id) => states.Get(id.Value).TryGetValue(out var state, out _) ? new DeviceStateObject(state) : null;

    /// <inheritdoc/>
    public bool IsServerUnavailable(DeviceId device) => states.Get(device.Value).TryGetValue(out var state, out _) && state.ServerUnavailable;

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
            if (states.Get(other.Value).TryGetValue(out var state, out _) && state.Properties.TryGetValue(path, out var property) && property.Value is { } value)
            {
                values.Add(value);
            }
        }

        return values;
    }
}
