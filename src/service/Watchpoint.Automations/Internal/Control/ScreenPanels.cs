using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Automations.Internal.Control;

/// <summary>
/// What automations show on screens (spec AUT §7.8), for whoever sees it. Every node knows it from the log and tells its own sessions. Each person sees only the cameras
/// they may see live now, and how many others there are.
/// </summary>
/// <param name="runs">The runs.</param>
/// <param name="cameras">The rights on cameras.</param>
/// <param name="groups">The members of the groups.</param>
/// <param name="time">The clock.</param>
internal sealed class ScreenPanels(RunStore runs, CameraFinder cameras, IUserGroupService groups, TimeProvider time)
{
    /// <summary>What is shown to somebody now: of each automation the last one, the newest first.</summary>
    /// <param name="caller">Who.</param>
    /// <returns>What is shown.</returns>
    public IReadOnlyList<ScreensShownBody> For(Caller caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var now = time.GetUtcNow();
        return [.. runs.Shown().Where(s => s.Until > now && groups.Includes(s.To, caller.User, caller.Workstation)).OrderByDescending(s => s.At).DistinctBy(s => s.Automation)];
    }

    /// <summary>One of those that are shown to somebody now.</summary>
    /// <param name="caller">Who.</param>
    /// <param name="run">The run.</param>
    /// <param name="number">The number of the step.</param>
    /// <returns>What is shown, or <see langword="null"/>.</returns>
    public ScreensShownBody? Find(Caller caller, AutomationRunId run, int number) => For(caller).FirstOrDefault(s => s.Run == run && s.Number == number);

    /// <summary>The cameras of a panel that somebody may see live now.</summary>
    /// <param name="caller">Who.</param>
    /// <param name="shown">What is shown.</param>
    /// <returns>The cameras.</returns>
    public IReadOnlyList<DeviceId> Seen(Caller caller, ScreensShownBody shown)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(shown);
        return [.. shown.Cameras.Where(c => cameras.May(caller.User, CameraFinder.Live, c))];
    }
}
