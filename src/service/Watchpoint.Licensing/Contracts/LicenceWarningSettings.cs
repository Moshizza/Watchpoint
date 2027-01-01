namespace Watchpoint.Licensing.Contracts;

/// <summary>Who is warned about the licence besides those who hold <c>config.licence</c>, how, and when (spec LIC §10).</summary>
/// <param name="Recipients">Users, groups and contacts.</param>
/// <param name="Email">Whether by e-mail.</param>
/// <param name="Sms">Whether by SMS.</param>
/// <param name="Webhooks">The webhook endpoints that are told.</param>
/// <param name="DaysBefore">The days before the end on which it is told.</param>
/// <param name="DailyInGrace">Every day of a grace period; otherwise on its first and its last day.</param>
/// <param name="Tell">What is told.</param>
public sealed record LicenceWarningSettings(
    IReadOnlyList<WarningRecipient> Recipients,
    bool Email,
    bool Sms,
    IReadOnlyList<string> Webhooks,
    IReadOnlyList<int> DaysBefore,
    bool DailyInGrace,
    WarningSubjects Tell)
{
    /// <summary>The most recipients that can be chosen; a group counts as one.</summary>
    public const int MaxRecipients = 50;

    /// <summary>The most webhook endpoints.</summary>
    public const int MaxWebhooks = 10;

    /// <summary>The most days before the end.</summary>
    public const int MaxSteps = 10;

    /// <summary>The earliest day before the end.</summary>
    public const int MaxDaysBefore = 90;

    /// <summary>Gets what holds until somebody changes it: nobody is chosen.</summary>
    public static LicenceWarningSettings Default { get; } = new([], true, false, [], [30, 14, 7, 1], true, new WarningSubjects(true, true, true, true));
}

/// <summary>What the chosen people are told; each can be switched off for them.</summary>
/// <param name="Term">The end of a subscription, trial or demo.</param>
/// <param name="CheckIn">An online check-in that is overdue.</param>
/// <param name="Grace">The start and the end of a grace period.</param>
/// <param name="Restriction">The restriction of the site.</param>
public sealed record WarningSubjects(bool Term, bool CheckIn, bool Grace, bool Restriction);
