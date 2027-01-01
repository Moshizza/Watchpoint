using Watchpoint.Kernel.Results;

namespace Watchpoint.Integration.Abstractions.Features.Video;

/// <summary>
/// The refusals of a video provider the node has a text for (spec VID §12). Any other error of a connector is shown as
/// <see cref="SourceFailed"/>, without its arguments.
/// </summary>
public static class VideoProviderErrors
{
    /// <summary>The connection does not have the camera, or no video at all.</summary>
    public const string NoProvider = "video.camera.no_provider";

    /// <summary>The camera cannot do that.</summary>
    public const string Unsupported = "video.capability.unsupported";

    /// <summary>The camera does not answer.</summary>
    public const string Offline = "video.camera.offline";

    /// <summary>The camera refuses the user or the password, and is not asked with them for some time.</summary>
    public const string SignInRefused = "video.camera.signin_refused";

    /// <summary>The system did not give what was asked for.</summary>
    public const string SourceFailed = "video.source.failed";

    /// <summary>There is no recording at that time.</summary>
    public const string NoRecording = "video.recording.none";

    /// <summary>The picture is larger than <see cref="VideoSnapshot.MaxBytes"/>.</summary>
    public const string PictureTooLarge = "video.snapshot.too_large";

    /// <summary>The preset does not exist.</summary>
    public const string PresetNotFound = "video.preset.not_found";

    /// <summary>The connection does not have the camera, or no video at all.</summary>
    /// <returns>The error.</returns>
    public static Error NoProviderError() => Error.Unprocessable(NoProvider);

    /// <summary>The camera cannot do that.</summary>
    /// <param name="feature">What was asked for, e.g. <c>playback</c>.</param>
    /// <returns>The error.</returns>
    public static Error UnsupportedError(string feature) => Error.Unprocessable(Unsupported, ("feature", feature));

    /// <summary>The camera does not answer.</summary>
    /// <returns>The error.</returns>
    public static Error OfflineError() => Error.Unavailable(Offline);

    /// <summary>The camera refuses the user or the password, and is not asked with them for some time: it would lock the user.</summary>
    /// <param name="nextTry">After which time they are tried again.</param>
    /// <returns>The error.</returns>
    public static Error SignInRefusedError(TimeSpan nextTry) => Error.Unavailable(SignInRefused, ("minutes", Math.Max(1, (int)Math.Ceiling(nextTry.TotalMinutes))));

    /// <summary>The system did not give what was asked for.</summary>
    /// <returns>The error.</returns>
    public static Error SourceFailedError() => Error.Unavailable(SourceFailed);

    /// <summary>There is no recording at that time.</summary>
    /// <returns>The error.</returns>
    public static Error NoRecordingError() => Error.NotFound(NoRecording);

    /// <summary>The picture is larger than <see cref="VideoSnapshot.MaxBytes"/>.</summary>
    /// <returns>The error.</returns>
    public static Error PictureTooLargeError() => Error.Unprocessable(PictureTooLarge, ("max", VideoSnapshot.MaxBytes));

    /// <summary>The preset does not exist.</summary>
    /// <param name="preset">The preset.</param>
    /// <returns>The error.</returns>
    public static Error PresetNotFoundError(string preset) => Error.NotFound(PresetNotFound, ("preset", preset));
}
