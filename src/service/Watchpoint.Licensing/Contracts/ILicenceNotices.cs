namespace Watchpoint.Licensing.Contracts;

/// <summary>Tells the people who may manage the licence (spec LIC §10); the host connects it to the notifications.</summary>
public interface ILicenceNotices
{
    /// <summary>Sends a notice; one with a known <see cref="LicenceNotice.Id"/> is not sent again, whichever node asks.</summary>
    /// <param name="notice">The notice.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether it was taken; if not, it is asked again.</returns>
    Task<bool> SendAsync(LicenceNotice notice, CancellationToken ct);
}

/// <summary>What a <see cref="LicenceNotice"/> says.</summary>
public enum LicenceNoticeKind
{
    /// <summary>The portal issued the licence, which is in force now.</summary>
    Issued,

    /// <summary>The portal refused the request.</summary>
    Rejected,

    /// <summary>The portal wants the request corrected.</summary>
    NeedsCorrection,

    /// <summary>The licence that the portal issued could not be imported.</summary>
    ImportRefused,

    /// <summary>The licence ends at <see cref="LicenceNotice.Until"/>.</summary>
    Ending,

    /// <summary>The trial ends at <see cref="LicenceNotice.Until"/>.</summary>
    TrialEnding,

    /// <summary>There is a problem, and the site is restricted at <see cref="LicenceNotice.Until"/> if it stays.</summary>
    Grace,

    /// <summary>The site is restricted because of a problem.</summary>
    Restricted,

    /// <summary>The licence is used by another machine or installation as well.</summary>
    Copied,
}

/// <summary>Something to tell about the licence.</summary>
/// <param name="Id">The same on every node and after a restart.</param>
/// <param name="Kind">What it says.</param>
/// <param name="Problem">The problem, for <see cref="LicenceNoticeKind.Grace"/> and <see cref="LicenceNoticeKind.Restricted"/>.</param>
/// <param name="Until">The date it is about.</param>
public sealed record LicenceNotice(Guid Id, LicenceNoticeKind Kind, LicenceIssueKind? Problem = null, DateTimeOffset? Until = null);
