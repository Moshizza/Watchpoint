namespace Watchpoint.Licensing.Contracts;

/// <summary>Why the last check-in of an online-validated licence did not succeed (spec LIC §9).</summary>
public enum CheckInFailure
{
    /// <summary>The portal does not answer, or wants to be asked later.</summary>
    Unreachable,

    /// <summary>The system clock of the server is wrong: the portal accepts a difference of five minutes.</summary>
    Clock,

    /// <summary>The portal does not know this licence for this installation.</summary>
    Refused,

    /// <summary>Something else than the portal answered, as a proxy or another server at that address.</summary>
    Unexpected,

    /// <summary>The licence was revoked.</summary>
    Revoked,

    /// <summary>The site cannot read its own key to sign the check-in.</summary>
    Key,

    /// <summary>This build has no key to check the answers of the portal with: it is no release for online licences.</summary>
    NoAnswerKey,
}
