namespace Watchpoint.Identity.Contracts;

/// <summary>Script users that Watchpoint makes for itself (spec IDN §3): each does one thing, and nothing else may act as them.</summary>
public static class BuiltInUsers
{
    /// <summary>The login of "Alarm actions", which runs the commands of alarm rules (ALM §15).</summary>
    public const string AlarmActions = "alarm-actions";

    /// <summary>Whether a user is one of them.</summary>
    /// <param name="user">The user.</param>
    /// <returns><see langword="true"/> for a script user that Watchpoint made.</returns>
    public static bool Contains(User user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return user.Kind == UserKind.Script && string.Equals(user.Login, AlarmActions, StringComparison.OrdinalIgnoreCase);
    }
}
