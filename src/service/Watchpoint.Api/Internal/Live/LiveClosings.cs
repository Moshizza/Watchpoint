using Watchpoint.Identity.Contracts;

namespace Watchpoint.Api.Internal.Live;

/// <summary>The reasons of <c>Closing</c> that concern one session (spec API §8.6).</summary>
internal static class LiveClosings
{
    public const string SessionRevoked = "sessionRevoked";

    /// <summary>The web session was the oldest one of a person who signed in elsewhere.</summary>
    public const string SignedInElsewhere = "signedInElsewhere";

    /// <summary>The web session goes on, but not from this network.</summary>
    public const string NetworkNotAllowed = "networkNotAllowed";

    /// <summary>What a client is told about the end of its session.</summary>
    /// <param name="reason">The reason kept with the session.</param>
    /// <returns>The reason of <c>Closing</c>.</returns>
    public static string Of(string? reason) => reason == SessionEndReasons.SignedInElsewhere ? SignedInElsewhere : SessionRevoked;
}
