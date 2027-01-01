using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Automations.Internal.Engine;

/// <summary>The values of a device for an automation: what is personal is not known to it unless its identity may see that of the device (spec MOD §4.4).</summary>
/// <param name="personal">What is personal.</param>
/// <param name="rights">What the identity may see.</param>
internal sealed class PersonalValues(PersonalData personal, IRightsEvaluator rights)
{
    private static readonly PermissionCode _view = PermissionCode.FromTrusted(PersonalData.Permission);

    /// <summary>A value of a property as all readers may see it.</summary>
    /// <param name="readers">The identity; in a dry run also the tester, who sees the values.</param>
    /// <param name="device">The device.</param>
    /// <param name="path">The property.</param>
    /// <param name="value">Its value.</param>
    /// <param name="at">The time the rights are asked for.</param>
    /// <returns>The value, without what one of them may not see.</returns>
    public WpValue Of(IReadOnlyList<UserId> readers, Device device, PropertyPath path, WpValue value, DateTimeOffset at) =>
        !personal.In(device.Type, path) || readers.All(r => May(r, device, at)) ? value : personal.Remove(device.Type, path, value);

    /// <summary>The personal fields of an event that an identity may not see.</summary>
    /// <param name="reader">The identity.</param>
    /// <param name="device">The device.</param>
    /// <param name="kind">The event.</param>
    /// <param name="fields">Its fields.</param>
    /// <param name="at">The time the right is asked for.</param>
    /// <returns>The names of the fields.</returns>
    public IReadOnlyCollection<string> Hidden(UserId reader, Device device, EventPath kind, IEnumerable<string> fields, DateTimeOffset at) =>
        personal.OfEvent(device.Type, kind.Value, fields) is { Count: > 0 } found && !May(reader, device, at) ? found : [];

    private bool May(UserId reader, Device device, DateTimeOffset at) => rights.Authorize(reader, _view, new AuthorizationTarget.Device(device.Id), at).Allowed;
}
