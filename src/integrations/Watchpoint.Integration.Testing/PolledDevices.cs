using System.Text.Json;
using Watchpoint.Integration.Abstractions.Model;

namespace Watchpoint.Integration.Testing;

/// <summary>Two devices that the connector polls, for INT-C-036: one is switched off, and the other shows that polling goes on.</summary>
/// <param name="SwitchedOff">The device that is switched off.</param>
/// <param name="StaysOn">The other one.</param>
/// <param name="Interval">How often the connector polls them.</param>
/// <param name="Contacts">
/// How many times the simulator was asked for a device so far. Of the switched-off one every request counts. Of the other one a whole poll counts once,
/// however many requests it makes: the kit takes two of them as the sign that what ran before has ended.
/// </param>
/// <param name="Settings">Settings with both devices, when those of the suite do not have them.</param>
public sealed record PolledDevices(DeviceHandle SwitchedOff, DeviceHandle StaysOn, TimeSpan Interval, Func<DeviceHandle, long> Contacts, JsonElement? Settings = null);
