namespace Watchpoint.Notifications.Contracts;

/// <summary>What the health dashboard shows of the GSM modems (spec NOT §9.2, HLT §5).</summary>
public interface IModemStatus
{
    /// <summary>Reads the last state of every modem of the site.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The states, by channel instance; a modem that nobody looked at yet is not there.</returns>
    Task<IReadOnlyList<ModemReading>> ModemsAsync(CancellationToken ct);
}

/// <summary>The state of a modem.</summary>
/// <param name="Channel">The channel instance.</param>
/// <param name="Status"><c>ready</c>, <c>unreachable</c>, <c>silent</c>, <c>noSim</c>, <c>pinMissing</c>, <c>pinRefused</c>, <c>blocked</c>, <c>noNetwork</c> or <c>nodeAway</c>.</param>
/// <param name="Signal">The signal in percent, when it is known.</param>
public sealed record ModemReading(string Channel, string Status, int? Signal);
