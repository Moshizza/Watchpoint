namespace Watchpoint.Integration.Simulator.Engine.Behaviours;

public static class IoBehaviour
{
    public static void TickInput(
        DeviceRuntimeState state,
        TimeSpan delta,
        DateTimeOffset now,
        ActivityRates rates,
        double rateMultiplier,
        SimulatedSite site,
        bool randomEnabled = true)
    {
        if (!randomEnabled)
        {
            return;
        }

        double hours = delta.TotalHours;
        double actP = rates.ZoneActivationsPerHour * rateMultiplier * hours;
        if (state.Random.NextDouble() < actP)
        {
            bool cur = state.Properties.TryGetValue("binaryValue.value", out var b) && b is true;
            bool nextVal = !cur;
            state.Properties["binaryValue.value"] = nextVal;

            site.EmitChange(state.Device.NativeId, new Dictionary<string, object?>
            {
                ["binaryValue.value"] = nextVal,
            }, now);
        }
    }
}
