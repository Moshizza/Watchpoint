using System.Globalization;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Automations.Internal.Control;
using Watchpoint.Automations.Internal.Engine;

namespace Watchpoint.Automations.Internal.Live;

/// <summary>
/// What automations show, as popups (spec AUT §7.8, API §8.5): one for an automation, a later one takes its place. The occasion names the run and the step, with which the
/// page reads what is shown.
/// </summary>
internal sealed class ScreenPopups : ILivePopupSource
{
    private readonly ScreenPanels _panels;
    private readonly DateTimeOffset _started;

    public ScreenPopups(RunStore runs, ScreenPanels panels, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentNullException.ThrowIfNull(time);
        _panels = panels;
        _started = time.GetUtcNow();

        // For the life of the node. The run says which automation only while it is shown.
        runs.ScreensChanged += _ => Changed?.Invoke(null);
    }

    public event Action<Guid?>? Changed;

    public string Kind => "automation";

    public IReadOnlyList<LivePopup> OpenFor(ICurrentUser user, Guid? id = null)
    {
        ArgumentNullException.ThrowIfNull(user);
        return
        [
            .. _panels.For(new Caller(user.UserId, user.SessionId, user.ClientKind, user.WorkstationId))
                .Where(s => id is null || s.Automation.Value == id)
                .Select(s => new LivePopup(s.Automation.Value, Occasion(s), s.At < _started)),
        ];
    }

    /// <summary>Why it was opened.</summary>
    /// <param name="shown">What is shown.</param>
    /// <returns>The run and the number of the step.</returns>
    public static string Occasion(ScreensShownBody shown) => string.Create(CultureInfo.InvariantCulture, $"{shown.Run.Value:D}/{shown.Number}");
}
