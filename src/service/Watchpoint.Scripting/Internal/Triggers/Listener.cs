using System.Text.Json;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Registry.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Gateway;
using Watchpoint.Scripting.Internal.Hooks;

namespace Watchpoint.Scripting.Internal.Triggers;

/// <summary>A handler of a version, and what it listens to. Only the follower of one log asks at a time; two that ask at once find the same.</summary>
/// <param name="script">The version.</param>
/// <param name="handler">The id of the handler.</param>
/// <param name="kind">The member of <c>on</c>.</param>
/// <param name="filter">The filter; it fits its schema.</param>
/// <param name="schema">What the body of a webhook has to fit.</param>
internal sealed class Listener(ScriptDocument script, string handler, string kind, JsonElement filter, HookSchema? schema = null)
{
    private volatile Found? _found;
    private int _told;

    public ScriptDocument Script => script;

    public string Handler => handler;

    public string Kind => kind;

    public JsonElement Filter => filter;

    public HookSchema? Schema => schema;

    /// <summary>Gets whether the filter names devices, and nothing else counts then.</summary>
    public bool NamesDevices => filter.TryGetProperty("scope", out _) || filter.TryGetProperty("device", out _);

    /// <summary>A member of the filter.</summary>
    /// <param name="name">Its name.</param>
    /// <returns>It, or <see langword="null"/> when it was left out.</returns>
    public JsonElement? Member(string name) => filter.TryGetProperty(name, out var value) ? value : null;

    /// <summary>Whether a device is one the filter names, and the identity sees it. What it finds stays until the devices or the rights change.</summary>
    /// <param name="device">The device.</param>
    /// <param name="sight">What the identity sees now.</param>
    /// <param name="registry">The devices.</param>
    /// <param name="names">The names of the site.</param>
    /// <param name="selectors">Reads selectors.</param>
    /// <param name="problem">Why the filter finds nothing, once for the version; else <see langword="null"/>.</param>
    /// <returns>Whether it is.</returns>
    public bool Covers(DeviceId device, IVisibleScope sight, IRegistryReader registry, SiteNames names, Selectors selectors, out Error? problem)
    {
        problem = null;
        if (!SiteNames.Sees(sight, device))
        {
            return false;
        }

        if (!NamesDevices)
        {
            return true;
        }

        // Read before the devices: a change meanwhile makes the next record look again.
        var revision = registry.Revision;
        if (_found is not { } found || found.Revision != revision || found.Everything != sight.IsEverything || !ReferenceEquals(found.Sight, sight.Devices))
        {
            var devices = filter.TryGetProperty("device", out var one)
                ? names.Device(one, sight).Map(d => (IReadOnlySet<DeviceId>)new HashSet<DeviceId> { d.Id })
                : selectors.Read(filter.GetProperty("scope"), sight).Map(q => (IReadOnlySet<DeviceId>)registry.QueryDevices(q, new PageRequest(int.MaxValue)).Items.Select(d => d.Id).ToHashSet());
            if (!devices.TryGetValue(out var all, out var error))
            {
                problem = Interlocked.Exchange(ref _told, 1) == 0 ? error : null;
                all = new HashSet<DeviceId>();
            }

            _found = found = new Found(revision, sight.IsEverything, sight.Devices, all);
        }

        return found.Devices.Contains(device);
    }

    private sealed record Found(long Revision, bool Everything, IReadOnlySet<DeviceId>? Sight, IReadOnlySet<DeviceId> Devices);
}
