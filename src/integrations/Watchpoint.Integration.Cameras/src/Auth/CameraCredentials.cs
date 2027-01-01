namespace Watchpoint.Integration.Cameras.Auth;

/// <summary>The user and the password of a camera. Never printed.</summary>
internal sealed class CameraCredentials(string user, string password)
{
    /// <summary>Gets the user.</summary>
    public string User { get; } = user;

    /// <summary>Gets the password.</summary>
    public string Password { get; } = password;

    /// <summary>Whether both can be sent: a control character would end a line of a header.</summary>
    public bool Usable => User.Length > 0 && !User.Any(char.IsControl) && !Password.Any(char.IsControl);

    public override string ToString() => nameof(CameraCredentials);
}
