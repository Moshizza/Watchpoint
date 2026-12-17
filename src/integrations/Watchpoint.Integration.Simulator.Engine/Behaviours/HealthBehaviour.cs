namespace Watchpoint.Integration.Simulator.Engine.Behaviours;

public static class HealthBehaviour
{
    public static void Tick(
        DeviceRuntimeState state,
        TimeSpan delta,
        DateTimeOffset now,
        ActivityRates rates,
        double rateMultiplier,
        SimulatedSite site,
        bool randomEnabled = true)
    {
        if (state.Device.NativeId == "sim-root")
        {
            state.IsOnline = true;
            return;
        }

        // A device with faults reports them once at its first tick, then with every connectivity change.
        if (!state.InitialHealthReported)
        {
            state.InitialHealthReported = true;
            if (state.Faults.Count > 0)
            {
                site.EmitHealth(state.Device.NativeId, false, "connected", [.. state.Faults], null, now);
            }
        }

        if (state.IsOnline)
        {
            if (!randomEnabled)
            {
                return;
            }

            double offlinePerHour = rates.DeviceOfflinePerHour * rateMultiplier;
            double p = offlinePerHour * delta.TotalHours;
            if (state.Random.NextDouble() < p)
            {
                state.IsOnline = false;
                int minutes = state.Random.Next(1, 11);
                state.OfflineTimer = TimeSpan.FromMinutes(minutes);

                site.EmitHealth(state.Device.NativeId, false, "disconnected", state.Faults.Count > 0 ? [.. state.Faults] : null, "connectionLost", now);
            }
        }
        else
        {
            if (state.OfflineTimer.HasValue)
            {
                state.OfflineTimer -= delta;
                if (state.OfflineTimer <= TimeSpan.Zero)
                {
                    state.OfflineTimer = null;
                    state.IsOnline = true;
                    site.EmitHealth(state.Device.NativeId, false, "connected", state.Faults.Count > 0 ? [.. state.Faults] : null, "restored", now);
                }
            }
        }
    }
}
