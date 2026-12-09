using System.Text;
using Watchpoint.Integration.Snmp.Mib;
using Watchpoint.Integration.Snmp.Profiles;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Snmp.Traps;

/// <summary>An event a notification maps to.</summary>
/// <param name="Device">The device native id within the agent (<c>agent</c> for the agent's implicit device).</param>
/// <param name="Event">The event path.</param>
/// <param name="Payload">The payload.</param>
internal sealed record TrapEvent(string Device, string Event, IReadOnlyDictionary<string, WpValue> Payload);

/// <summary>
/// Maps notifications to device events through the agent's profiles (C-SNMP §6.3); a notification no mapping takes becomes the
/// generic <c>snmp.trapReceived</c> on the agent device, with at most 20 varbinds as text.
/// </summary>
internal static class TrapMapper
{
    /// <summary>The generic event of unmapped notifications.</summary>
    public const string TrapReceived = "snmp.trapReceived";

    public const int MaxVarbinds = 20;

    public const int MaxVarbindText = 4000;

    /// <summary>Maps a notification; <paramref name="knownDevice"/> says whether a native id is in the agent's inventory.</summary>
    public static IReadOnlyList<TrapEvent> Map(TrapNotification notification, IReadOnlyList<DeviceProfile> profiles, MibRepository mibs,
        Func<string, bool> knownDevice, string? source = null)
    {
        var events = new List<TrapEvent>();
        foreach (var mapping in profiles.SelectMany(p => p.Traps).Where(t => t.Notification == notification.Oid))
        {
            var device = ProfileLoader.AgentDeviceId;
            if (mapping.Device is { } template)
            {
                var rendered = template.Render(reference => Find(notification, reference)?.Value.Text);
                if (string.IsNullOrEmpty(rendered) || !knownDevice(rendered))
                {
                    continue;
                }

                device = rendered;
            }

            var payload = new Dictionary<string, WpValue>(StringComparer.Ordinal);
            foreach (var (field, oid) in mapping.Payload)
            {
                if (Find(notification, oid) is { } varbind)
                {
                    payload[field] = WpValue.String(Display(mibs, varbind));
                }
            }

            events.Add(new TrapEvent(device, mapping.Event, payload));
        }

        if (events.Count == 0)
        {
            var payload = new Dictionary<string, WpValue>(StringComparer.Ordinal)
            {
                ["oid"] = WpValue.String(notification.Oid),
                ["varbinds"] = WpValue.String(Describe(notification, mibs)),
            };
            if (source is not null)
            {
                payload["source"] = WpValue.String(source);
            }

            events.Add(new TrapEvent(ProfileLoader.AgentDeviceId, TrapReceived, payload));
        }

        return events;
    }

    /// <summary>The varbind a profile reference names: the same OID, or an instance of it (<c>ifIndex</c> → <c>ifIndex.3</c>).</summary>
    private static SnmpVarbind? Find(TrapNotification notification, string oid) =>
        notification.Varbinds.FirstOrDefault(v => v.Oid == oid) ?? notification.Varbinds.FirstOrDefault(v => v.Oid.StartsWith(oid + ".", StringComparison.Ordinal));

    /// <summary>The varbinds as <c>name = value</c> lines with MIB names and enumeration labels, at most 20 and 4,000 characters.</summary>
    public static string Describe(TrapNotification notification, MibRepository mibs)
    {
        var text = new StringBuilder();
        foreach (var varbind in notification.Varbinds.Take(MaxVarbinds))
        {
            if (text.Length > 0)
            {
                text.Append("; ");
            }

            text.Append(mibs.NameOf(varbind.Oid)).Append(" = ").Append(Display(mibs, varbind));
        }

        return text.Length <= MaxVarbindText ? text.ToString() : text.ToString(0, MaxVarbindText - 1) + "…";
    }

    private static string Display(MibRepository mibs, SnmpVarbind varbind) =>
        varbind.Value.Number is { } n && mibs.Lookup(varbind.Oid, out _) is { } node && mibs.TypeOf(node)?.Enums is { } enums
            && enums.TryGetValue((long)n, out var label)
            ? label
            : varbind.Value.Text;
}
