namespace Watchpoint.Integration.Abstractions.Features.Video;

/// <summary>Which of the streams of a camera.</summary>
public enum StreamProfile
{
    /// <summary>The full picture.</summary>
    Main,

    /// <summary>The small stream, for tiles.</summary>
    Sub,

    /// <summary>The connector chooses.</summary>
    Auto,
}

/// <summary>What a camera can be asked to do with its lens and position.</summary>
[Flags]
public enum PtzFeatures
{
    /// <summary>Nothing: a fixed camera.</summary>
    None = 0,

    /// <summary><see cref="PtzOperation.ContinuousMove"/> and <see cref="PtzOperation.Stop"/>.</summary>
    ContinuousMove = 1,

    /// <summary><see cref="PtzOperation.GotoPreset"/>.</summary>
    Presets = 2,

    /// <summary><see cref="PtzOperation.Home"/>.</summary>
    Home = 4,

    /// <summary><see cref="PtzOperation.ClickToCentre"/>.</summary>
    ClickToCentre = 8,

    /// <summary><see cref="PtzOperation.AreaZoom"/>.</summary>
    AreaZoom = 16,

    /// <summary><see cref="PtzOperation.Focus"/>.</summary>
    Focus = 32,

    /// <summary><see cref="PtzOperation.Iris"/>.</summary>
    Iris = 64,
}

/// <summary>What a camera and its system can do. Everything is off unless the connector says so.</summary>
public sealed record VideoCapabilities
{
    /// <summary>Gets a value indicating whether there is live video.</summary>
    public bool Live { get; init; }

    /// <summary>Gets a value indicating whether there is a <see cref="StreamProfile.Sub"/> stream besides the main one.</summary>
    public bool SubStream { get; init; }

    /// <summary>Gets a value indicating whether recordings can be played.</summary>
    public bool Playback { get; init; }

    /// <summary>Gets the playback speeds besides 1; empty when there are none.</summary>
    public IReadOnlyList<double> PlaybackSpeeds { get; init; } = [];

    /// <summary>Gets what the camera can move.</summary>
    public PtzFeatures Ptz { get; init; }

    /// <summary>Gets a value indicating whether the system gives pictures; otherwise the node takes one from the stream.</summary>
    public bool Snapshot { get; init; }

    /// <summary>Gets the content types an export can have, e.g. <c>video/mp4</c>; empty when the system cannot export.</summary>
    public IReadOnlyList<string> ExportFormats { get; init; } = [];

    /// <summary>Gets a value indicating whether an export can be protected with a password.</summary>
    public bool ExportPassword { get; init; }

    /// <summary>Gets a value indicating whether bookmarks can be set.</summary>
    public bool Bookmarks { get; init; }

    /// <summary>Gets a value indicating whether the stream has sound.</summary>
    public bool Audio { get; init; }

    /// <summary>Gets a value indicating whether the system hides parts of the picture.</summary>
    public bool PrivacyMasks { get; init; }
}

/// <summary>Where a stream is.</summary>
/// <param name="Url">The address: <c>rtsp</c>, <c>rtsps</c>, <c>http</c> or <c>https</c>, reachable from the nodes. Other kinds are refused.</param>
/// <param name="Credentials">How to sign in, if that is needed; never as a part of <paramref name="Url"/>.</param>
/// <param name="ExpiresAt">Until when the address can be opened, for systems that give one for a short time.</param>
/// <param name="Codec"><c>h264</c>, <c>h265</c> or <c>mjpeg</c>, if known.</param>
/// <param name="Audio">Whether the stream has sound.</param>
public sealed record StreamSource(Uri Url, StreamCredentials? Credentials, DateTimeOffset? ExpiresAt, string? Codec, bool Audio)
{
    /// <summary>Returns the kind of address and the host only: a path or a query can hold a token.</summary>
    /// <returns>The text.</returns>
    public override string ToString() => $"{nameof(StreamSource)} {{ {(Url is { IsAbsoluteUri: true } ? Url.Scheme + "://" + Url.Authority[(Url.Authority.LastIndexOf('@') + 1)..] : "?")}, {Codec} }}";
}

/// <summary>The sign-in of a stream.</summary>
/// <param name="User">The user name.</param>
/// <param name="Password">The password.</param>
public sealed record StreamCredentials(string User, string Password)
{
    /// <summary>Returns a text without the credentials.</summary>
    /// <returns>The text.</returns>
    public override string ToString() => nameof(StreamCredentials);
}

/// <summary>A picture.</summary>
/// <param name="Image">The file.</param>
/// <param name="ContentType"><c>image/jpeg</c> or <c>image/png</c>.</param>
/// <param name="At">When it was taken.</param>
public sealed record VideoSnapshot(ReadOnlyMemory<byte> Image, string ContentType, DateTimeOffset At)
{
    /// <summary>The largest picture, in bytes. A larger one is refused with <see cref="VideoProviderErrors.PictureTooLarge"/>: a connector asks the camera for a smaller one.</summary>
    public const int MaxBytes = 5 * 1024 * 1024;
}
