using Watchpoint.Integration.Simulator.Engine.Behaviours;

namespace Watchpoint.Integration.Simulator.Engine;

public sealed class DeviceRuntimeState
{
    public SimDevice Device { get; }
    public Random Random { get; }
    public Dictionary<string, object?> Properties { get; } = new(StringComparer.Ordinal);
    public bool IsOnline { get; set; } = true;

    /// <summary>Health fault codes of the device (MOD <c>health.faults</c>), reported with its health, never as properties.</summary>
    public List<string> Faults { get; } = [];

    /// <summary>Whether the initial health (with <see cref="Faults"/>) has been emitted.</summary>
    public bool InitialHealthReported { get; set; }

    public TimeSpan? DoorCloseTimer { get; set; }
    public TimeSpan? HeldOpenTimer { get; set; }
    public bool IsInPassage { get; set; }
    public bool IsHeldOpen { get; set; }
    public bool IsForced { get; set; }

    public string AreaState { get; set; } = "disarmed";
    public TimeSpan? ExitDelayTimer { get; set; }

    public TimeSpan? ZoneActiveTimer { get; set; }
    public TimeSpan? ZoneFaultTimer { get; set; }
    public bool IsBypassed { get; set; }

    public double AnalogValue { get; set; } = 21.0;
    public TimeSpan AnalogStepTimer { get; set; } = TimeSpan.Zero;
    public TimeSpan? HeatSpikeTimer { get; set; }

    public TimeSpan? OfflineTimer { get; set; }

    public DeviceRuntimeState(SimDevice device, Random random)
    {
        Device = device;
        Random = random;

        InitializeDefaultProperties();
    }

    private void InitializeDefaultProperties()
    {
        switch (Device.TypeId)
        {
            case "ac.door":
                Properties["doorPosition.position"] = "closed";
                Properties["lockable.lockState"] = "locked";
                Properties["doorMode.mode"] = "normal";
                break;
            case "ac.reader":
                // Battery low on 2 % of readers (C-SIM §6): a health fault reported through HealthBehaviour /
                // ReportDeviceHealth (IRT §8), not a property — no reader type declares a battery property.
                if (Random.NextDouble() < 0.02)
                {
                    Faults.Add("batteryLow");
                }
                break;
            case "intrusion.area":
                Properties["armable.armState"] = "disarmed";
                break;
            case "intrusion.zone":
                Properties["zoneInput.state"] = "normal";
                Properties["bypassable.bypassed"] = false;
                break;
            case "generic.binary-input":
                Properties["binaryValue.value"] = false;
                break;
            case "generic.binary-output":
                Properties["binaryValue.value"] = false;
                Properties["switchable.on"] = false;
                break;
            case "generic.analog-input":
                Properties["measurement.value"] = AnalogValue;
                break;
            case "video.camera":
                Properties["video.streaming"] = "available";
                Properties["video.recording"] = Video.CameraFeatures.IsRecorded(Device.NativeId);
                break;
        }
    }

    /// <summary>Advances the device's timers and, when <paramref name="randomEnabled"/>, its random activity.</summary>
    public void Tick(TimeSpan delta, DateTimeOffset now, ActivityRates rates, double rateMultiplier, SimulatedSite site, bool randomEnabled = true)
    {
        HealthBehaviour.Tick(this, delta, now, rates, rateMultiplier, site, randomEnabled);

        if (!IsOnline)
        {
            return;
        }

        switch (Device.TypeId)
        {
            case "ac.door":
                DoorBehaviour.Tick(this, delta, now, rates, rateMultiplier, site, randomEnabled);
                break;
            case "intrusion.area":
                IntrusionBehaviour.TickArea(this, delta, now, rates, rateMultiplier, site, randomEnabled);
                break;
            case "intrusion.zone":
                IntrusionBehaviour.TickZone(this, delta, now, rates, rateMultiplier, site, randomEnabled);
                break;
            case "generic.binary-input":
                IoBehaviour.TickInput(this, delta, now, rates, rateMultiplier, site, randomEnabled);
                break;
            case "generic.analog-input":
                AnalogBehaviour.Tick(this, delta, now, rates, rateMultiplier, site, randomEnabled);
                break;
        }
    }

    public CommandExecutionResult ExecuteCommand(
        string command,
        IReadOnlyDictionary<string, object?> args,
        DateTimeOffset now,
        SimulatedSite site)
    {
        if (command == "openable.open" && Device.TypeId != "ac.door")
        {
            return new CommandExecutionResult(false, "NotSupported", "sim.errors.notSupported");
        }

        switch (command)
        {
            case "openable.open":
                {
                    string currentMode = Properties.TryGetValue("doorMode.mode", out var m) ? m?.ToString() ?? "normal" : "normal";
                    if (string.Equals(currentMode, "lockedDown", StringComparison.OrdinalIgnoreCase))
                    {
                        return new CommandExecutionResult(false, "InvalidState", "sim.errors.lockedDown");
                    }

                    int durationSec = 5;
                    if (args.TryGetValue("duration", out var durObj))
                    {
                        if (durObj is int d) durationSec = d;
                        else if (int.TryParse(durObj?.ToString(), out var dParsed)) durationSec = dParsed;
                    }

                    Properties["lockable.lockState"] = "unlocked";
                    Properties["doorPosition.position"] = "open";
                    DoorCloseTimer = TimeSpan.FromSeconds(durationSec);

                    site.EmitEvent(Device.NativeId, "openable.opened", new Dictionary<string, object?>(), now);
                    site.EmitChange(Device.NativeId, new Dictionary<string, object?>
                    {
                        ["lockable.lockState"] = "unlocked",
                        ["doorPosition.position"] = "open",
                    }, now);

                    return new CommandExecutionResult(true);
                }

            case "lockable.lock":
                {
                    Properties["lockable.lockState"] = "locked";
                    site.EmitChange(Device.NativeId, new Dictionary<string, object?> { ["lockable.lockState"] = "locked" }, now);
                    return new CommandExecutionResult(true);
                }

            case "lockable.unlock":
                {
                    Properties["lockable.lockState"] = "unlocked";
                    site.EmitChange(Device.NativeId, new Dictionary<string, object?> { ["lockable.lockState"] = "unlocked" }, now);
                    return new CommandExecutionResult(true);
                }

            case "doorMode.setMode":
                {
                    string newMode = args.TryGetValue("mode", out var mObj) ? mObj?.ToString() ?? "normal" : "normal";
                    Properties["doorMode.mode"] = newMode;
                    var changes = new Dictionary<string, object?> { ["doorMode.mode"] = newMode };

                    if (string.Equals(newMode, "emergencyOpen", StringComparison.OrdinalIgnoreCase))
                    {
                        Properties["lockable.lockState"] = "unlocked";
                        Properties["doorPosition.position"] = "open";
                        changes["lockable.lockState"] = "unlocked";
                        changes["doorPosition.position"] = "open";
                    }

                    site.EmitChange(Device.NativeId, changes, now);
                    return new CommandExecutionResult(true);
                }

            case "armable.arm":
                {
                    var openZones = IntrusionBehaviour.GetOpenZonesForArea(Device.NativeId, site);
                    if (openZones.Count > 0)
                    {
                        site.EmitEvent(Device.NativeId, "armable.armFailed", new Dictionary<string, object?>
                        {
                            ["openZones"] = openZones,
                        }, now);

                        return new CommandExecutionResult(
                            false,
                            "InvalidState",
                            "sim.errors.zonesOpen",
                            // Message arguments are scalars (a list would reach the operator as its type name): the
                            // zones' names, joined, and their count for the plural.
                            new Dictionary<string, object?> { ["zones"] = ZoneNames(openZones, site), ["count"] = openZones.Count });
                    }

                    AreaState = "arming";
                    ExitDelayTimer = TimeSpan.FromSeconds(30);
                    Properties["armable.armState"] = "arming";
                    site.EmitChange(Device.NativeId, new Dictionary<string, object?> { ["armable.armState"] = "arming" }, now);
                    return new CommandExecutionResult(true);
                }

            case "armable.disarm":
                {
                    AreaState = "disarmed";
                    ExitDelayTimer = null;
                    Properties["armable.armState"] = "disarmed";
                    site.EmitChange(Device.NativeId, new Dictionary<string, object?> { ["armable.armState"] = "disarmed" }, now);
                    site.EmitEvent(Device.NativeId, "armable.disarmed", new Dictionary<string, object?>(), now);
                    return new CommandExecutionResult(true);
                }

            case "armable.cancelArming":
                {
                    if (AreaState != "arming" && AreaState != "exitDelay")
                    {
                        return new CommandExecutionResult(false, "InvalidState", "sim.errors.notArming");
                    }

                    AreaState = "disarmed";
                    ExitDelayTimer = null;
                    Properties["armable.armState"] = "disarmed";
                    site.EmitChange(Device.NativeId, new Dictionary<string, object?> { ["armable.armState"] = "disarmed" }, now);
                    return new CommandExecutionResult(true);
                }

            case "bypassable.bypass":
                {
                    IsBypassed = true;
                    Properties["bypassable.bypassed"] = true;
                    site.EmitChange(Device.NativeId, new Dictionary<string, object?> { ["bypassable.bypassed"] = true }, now);
                    return new CommandExecutionResult(true);
                }

            case "bypassable.unbypass":
                {
                    IsBypassed = false;
                    Properties["bypassable.bypassed"] = false;
                    site.EmitChange(Device.NativeId, new Dictionary<string, object?> { ["bypassable.bypassed"] = false }, now);
                    return new CommandExecutionResult(true);
                }

            case "switchable.switchOn":
                {
                    Properties["binaryValue.value"] = true;
                    Properties["switchable.on"] = true;
                    site.EmitChange(Device.NativeId, new Dictionary<string, object?> { ["binaryValue.value"] = true, ["switchable.on"] = true }, now);
                    return new CommandExecutionResult(true);
                }

            case "switchable.switchOff":
                {
                    Properties["binaryValue.value"] = false;
                    Properties["switchable.on"] = false;
                    site.EmitChange(Device.NativeId, new Dictionary<string, object?> { ["binaryValue.value"] = false, ["switchable.on"] = false }, now);
                    return new CommandExecutionResult(true);
                }

            case "switchable.toggle":
                {
                    bool cur = Properties.TryGetValue("switchable.on", out var b) && b is true;
                    Properties["binaryValue.value"] = !cur;
                    Properties["switchable.on"] = !cur;
                    site.EmitChange(Device.NativeId, new Dictionary<string, object?> { ["binaryValue.value"] = !cur, ["switchable.on"] = !cur }, now);
                    return new CommandExecutionResult(true);
                }

            case "pulse.pulse":
                {
                    Properties["binaryValue.value"] = true;
                    Properties["switchable.on"] = true;
                    site.EmitChange(Device.NativeId, new Dictionary<string, object?> { ["binaryValue.value"] = true, ["switchable.on"] = true }, now);
                    Properties["binaryValue.value"] = false;
                    Properties["switchable.on"] = false;
                    site.EmitChange(Device.NativeId, new Dictionary<string, object?> { ["binaryValue.value"] = false, ["switchable.on"] = false }, now);
                    return new CommandExecutionResult(true);
                }

            case "health.refresh":
                {
                    site.EmitChange(Device.NativeId, new Dictionary<string, object?>(Properties), now);
                    return new CommandExecutionResult(true);
                }

            default:
                return new CommandExecutionResult(false, "NotSupported", "sim.errors.notSupported");
        }
    }

    private static string ZoneNames(IReadOnlyList<string> nativeIds, SimulatedSite site) =>
        string.Join(", ", nativeIds.Select(id => site.Inventory.Devices.FirstOrDefault(d => d.NativeId == id)?.VendorName ?? id));
}
