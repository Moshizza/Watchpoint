using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.Automations.Internal.Engine;

/// <summary>The device that started a run, as it is now: <c>device</c> in the expressions of its steps (spec AUT §4.1).</summary>
/// <param name="registry">The devices.</param>
/// <param name="types">Their types.</param>
/// <param name="states">Their states; every node has those of all partitions.</param>
/// <param name="personal">What of the values is personal.</param>
internal sealed class TriggerDevice(IRegistryReader registry, ITypeCatalog types, IStateReader states, PersonalValues personal)
{
    /// <summary>The device of a run, also without a state yet: then with what the registry knows.</summary>
    /// <param name="trigger">The values of <c>trigger</c>.</param>
    /// <param name="now">The time.</param>
    /// <param name="readers">The identity of the automation; in a dry run also the tester. Personal data that one of them may not see is not known.</param>
    /// <returns>The device; <see langword="null"/> when the trigger has none, or it is gone: then nothing about it is true.</returns>
    public IExprObject? Of(IReadOnlyDictionary<string, WpValue> trigger, DateTimeOffset now, params IReadOnlyList<UserId> readers)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        return trigger.TryGetValue("device", out var text) && text.Kind == WpValueKind.String && Guid.TryParse(text.AsString(), out var id)
            && registry.GetDevice(DeviceId.From(id)).TryGetValue(out var device, out _) && types.Get(device.Type).TryGetValue(out var type, out _)
                ? new DeviceObject(states.Get(id).TryGetValue(out var state, out _) ? state : null, device, type, registry, now, (path, value) => personal.Of(readers, device, path, value, now))
                : null;
    }
}
