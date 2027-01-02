using Watchpoint.Api.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>The devices, their states and their history (SCR §7 <c>devices</c>), as far as the identity may see them.</summary>
internal sealed class DevicesArea(
    IRegistryReader registry, IStateReader states, IPropertyHistory history, ITypeCatalog types, PersonalData personal, SiteNames names, Selectors selectors, TimeProvider time) : IScriptApiArea
{
    /// <summary>The devices one call gives out.</summary>
    public const int MaxDevices = PageRequest.MaxLimit;

    private static readonly PermissionCode _view = PermissionCode.FromTrusted("operate.devices.view");
    private static readonly PermissionCode _personal = PermissionCode.FromTrusted(PersonalData.Permission);

    public IReadOnlyList<ScriptApiMethod> Methods =>
    [
        new("devices.get", GetAsync),
        new("devices.find", FindAsync, Cost: 20),
        new("device.state", StateAsync),
        new("device.prop", PropertyAsync),
        new("device.history", HistoryAsync, Cost: 20),
        new("device.linked", LinkedAsync),
    ];

    private static ValueTask<IVisibleScope> SightAsync(ScriptCall call, CancellationToken ct) => call.Identity.GetVisibleScopeAsync(_view, ct);

    private async Task<Result<Device>> TargetAsync(ScriptCall call, CancellationToken ct) => names.Device(call.Arguments[0], await SightAsync(call, ct).ConfigureAwait(false));

    private async Task<Result<string>> GetAsync(ScriptCall call, CancellationToken ct) => (await TargetAsync(call, ct).ConfigureAwait(false)).Map(d => ScriptJson.Write(Describe(d)));

    private async Task<Result<string>> FindAsync(ScriptCall call, CancellationToken ct)
    {
        if (!selectors.Read(call.Arguments[0], await SightAsync(call, ct).ConfigureAwait(false)).TryGetValue(out var query, out var error))
        {
            return error;
        }

        var page = registry.QueryDevices(query, new PageRequest(MaxDevices));
        return page.NextCursor is null
            ? ScriptJson.Write(page.Items.Select(Describe).ToArray())
            : Error.Unprocessable(ScriptErrors.ApiTooManyResults, ("max", MaxDevices));
    }

    private async Task<Result<string>> StateAsync(ScriptCall call, CancellationToken ct)
    {
        if (!(await TargetAsync(call, ct).ConfigureAwait(false)).TryGetValue(out var device, out var error))
        {
            return error;
        }

        if (!states.Get(device.Id.Value).TryGetValue(out var state, out var unknown))
        {
            return unknown;
        }

        var known = await KnownAsync(call, device, ct).ConfigureAwait(false);
        return ScriptJson.Write(new ScriptDeviceState(
            device.Id.Value,
            state.Summary.State,
            state.Health.Connectivity,
            state.Health.Faults,
            state.Properties.ToDictionary(p => p.Key.Value, p => new ScriptPropertyState(ScriptJson.Plain(known(p.Value)), QualityOf(state, p.Value), p.Value.SourceTime ?? p.Value.ReceivedTime), StringComparer.Ordinal),
            state.UpdatedAt));
    }

    private async Task<Result<string>> PropertyAsync(ScriptCall call, CancellationToken ct)
    {
        if (!(await TargetAsync(call, ct).ConfigureAwait(false)).TryGetValue(out var device, out var error))
        {
            return error;
        }

        var path = call.Arguments[1].GetString()!;
        if (!types.Get(device.Type).TryGetValue(out var type, out _) || type.Properties.Keys.All(p => p.Value != path))
        {
            return SiteNames.NotFound(path);
        }

        var property = states.Get(device.Id.Value).TryGetValue(out var state, out _) ? state.Properties.FirstOrDefault(p => p.Key.Value == path).Value : null;
        return ScriptJson.Write(property is not null && QualityOf(state!, property) is Quality.Good or Quality.Uncertain
            ? ScriptJson.Plain((await KnownAsync(call, device, ct).ConfigureAwait(false))(property!))
            : null);
    }

    private async Task<Result<string>> HistoryAsync(ScriptCall call, CancellationToken ct)
    {
        if (!(await TargetAsync(call, ct).ConfigureAwait(false)).TryGetValue(out var device, out var error))
        {
            return error;
        }

        var range = call.Arguments[2];
        if (!ScriptJson.Time(range, "from", "/2").TryGetValue(out var from, out error) || !ScriptJson.Time(range, "to", "/2").TryGetValue(out var to, out error))
        {
            return error;
        }

        if (!PropertyPath.Parse(call.Arguments[1].GetString()).TryGetValue(out var path, out _))
        {
            return SiteNames.NotFound(call.Arguments[1].GetString()!);
        }

        TimeSpan? bucket = range.TryGetProperty("bucketSeconds", out var seconds) ? TimeSpan.FromSeconds(seconds.GetInt32()) : null;
        var read = await history.ReadAsync(call.Identity, new SeriesQuery(device.Id, path, from!.Value, to ?? time.GetUtcNow(), bucket), ct).ConfigureAwait(false);
        return read.Map(points => ScriptJson.Write(points.Select(p => new ScriptHistoryPoint(p.Time, ScriptJson.Plain(p.Value), p.Min, p.Avg, p.Max, p.Count)).ToArray()));
    }

    private async Task<Result<string>> LinkedAsync(ScriptCall call, CancellationToken ct)
    {
        var sight = await SightAsync(call, ct).ConfigureAwait(false);
        if (!names.Device(call.Arguments[0], sight).TryGetValue(out var device, out var error))
        {
            return error;
        }

        var kind = Enum.Parse<LinkKind>(call.Arguments[1].GetString()!, ignoreCase: true);
        var others = registry.GetLinks(device.Id, kind).Select(l => l.From == device.Id ? l.To : l.From).Distinct().Where(d => SiteNames.Sees(sight, d));
        return ScriptJson.Write(others.Select(d => registry.GetDevice(d).TryGetValue(out var other, out _) ? other : null).OfType<Device>()
            .OrderBy(SiteNames.NameOf, StringComparer.Ordinal).Select(Describe).ToArray());
    }

    /// <summary>What the identity may know of the values of a device: without what is personal, unless it may see that (MOD §4.6).</summary>
    private async ValueTask<Func<PropertyState, WpValue?>> KnownAsync(ScriptCall call, Device device, CancellationToken ct)
    {
        var all = SiteNames.Sees(await call.Identity.GetVisibleScopeAsync(_personal, ct).ConfigureAwait(false), device.Id);
        return property => all || property.Value is not { } value ? property.Value : personal.Remove(device.Type, property.Path, value);
    }

    private static Quality QualityOf(DeviceState state, PropertyState property) => state.ServerUnavailable ? Quality.Stale : property.Quality;

    private ScriptDevice Describe(Device device) => Describe(device, registry, types);

    /// <summary>A device as scripts read it.</summary>
    /// <param name="device">The device.</param>
    /// <param name="registry">The registry.</param>
    /// <param name="types">The types.</param>
    /// <returns>It.</returns>
    internal static ScriptDevice Describe(Device device, IRegistryReader registry, ITypeCatalog types)
    {
        var more = registry.GetEnrichment(device.Id);
        return new ScriptDevice(
            device.Id.Value, SiteNames.NameOf(device), device.Type.Id.Value, types.Get(device.Type).TryGetValue(out var type, out _) ? type.Category : Model.Documents.Category.Generic,
            device.LocationId.Value, more.LocationNames, more.TagKeys, device.Enabled, device.Maintenance);
    }
}
