namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>The trial of an installation that never had a licence (spec LIC §9): 30 days from the first evaluation.</summary>
internal static class TrialService
{
    public static readonly TimeSpan Length = TimeSpan.FromDays(30);

    public const int DeviceUnits = 50;

    /// <summary>How long before its end the trial's end is announced.</summary>
    public static readonly TimeSpan EndingNotice = TimeSpan.FromDays(7);
}
