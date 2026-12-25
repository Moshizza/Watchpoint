using Watchpoint.Portal.Accounts;

namespace Watchpoint.Portal.SignIn;

/// <summary>How far a sign-in is. Only <see cref="Complete"/> opens anything but the sign-in itself.</summary>
internal enum SessionStage
{
    /// <summary>The password was right; the code of the second factor is missing.</summary>
    SecondFactor,

    /// <summary>The password was right; this person needs a second factor and has none yet.</summary>
    SecondFactorSetup,

    Complete,
}

/// <summary>A session, kept in the database so that it can be ended there. The cookie holds a random value, the row its SHA-256.</summary>
internal sealed class PortalSession
{
    public required byte[] Id { get; init; }

    public Guid UserId { get; init; }

    public required SessionStage Stage { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset LastSeenAt { get; init; }

    public DateTimeOffset? EndedAt { get; init; }
}

/// <summary>The valid session of a request; <paramref name="Actor"/> only when the sign-in is complete.</summary>
internal sealed record CurrentSession(byte[] Id, Guid UserId, SessionStage Stage, Actor? Actor);
