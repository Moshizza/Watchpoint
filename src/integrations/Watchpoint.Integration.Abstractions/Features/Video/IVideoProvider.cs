using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Integration.Abstractions.Features.Video;

/// <summary>
/// Live and recorded video of the cameras of a connection (spec VID §5). The connector says where a stream is and passes on what a person asks for;
/// rights, tickets and the PTZ lock are the node's. Refusals are results (<see cref="VideoProviderErrors"/>); nothing a connector returns may
/// contain a password, except <see cref="StreamSource.Credentials"/>.
/// </summary>
public interface IVideoProvider
{
    /// <summary>Says what a camera can do. Answered from what the connector knows, without waiting for the camera.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The capabilities.</returns>
    ValueTask<Result<VideoCapabilities>> GetCapabilitiesAsync(DeviceHandle camera, CancellationToken ct);

    /// <summary>Says where the live stream is.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="profile">The stream; <see cref="StreamProfile.Auto"/> leaves the choice to the connector.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The source.</returns>
    ValueTask<Result<StreamSource>> GetLiveSourceAsync(DeviceHandle camera, StreamProfile profile, CancellationToken ct);

    /// <summary>Says where the recording is, from a time on.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="start">The start.</param>
    /// <param name="speed">The speed; 1 is real time.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The source.</returns>
    ValueTask<Result<StreamSource>> GetPlaybackSourceAsync(DeviceHandle camera, DateTimeOffset start, double speed, CancellationToken ct);

    /// <summary>Says what is recorded in a range.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="from">The start of the range.</param>
    /// <param name="until">The end of the range.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The timeline.</returns>
    ValueTask<Result<RecordingTimeline>> GetTimelineAsync(DeviceHandle camera, DateTimeOffset from, DateTimeOffset until, CancellationToken ct);

    /// <summary>Moves the camera, or changes its lens.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="operation">The operation.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success, or why not.</returns>
    ValueTask<Result> PtzAsync(DeviceHandle camera, PtzOperation operation, CancellationToken ct);

    /// <summary>Lists the preset positions.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The presets.</returns>
    ValueTask<Result<IReadOnlyList<PtzPreset>>> GetPresetsAsync(DeviceHandle camera, CancellationToken ct);

    /// <summary>Takes a picture.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="at">The time in the recording; <see langword="null"/> for now.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The picture, at most <see cref="VideoSnapshot.MaxBytes"/>.</returns>
    ValueTask<Result<VideoSnapshot>> GetSnapshotAsync(DeviceHandle camera, DateTimeOffset? at, CancellationToken ct);

    /// <summary>Starts an export in the system.</summary>
    /// <param name="request">What to export.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The export.</returns>
    ValueTask<Result<VideoExportHandle>> StartExportAsync(VideoExportRequest request, CancellationToken ct);

    /// <summary>Says how far an export is.</summary>
    /// <param name="handle">The export.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The status.</returns>
    ValueTask<Result<VideoExportStatus>> GetExportStatusAsync(VideoExportHandle handle, CancellationToken ct);

    /// <summary>Reads a part of a finished export.</summary>
    /// <param name="handle">The export.</param>
    /// <param name="offset">Where to start, in bytes.</param>
    /// <param name="count">The most bytes to return, at most <see cref="VideoExportStatus.MaxChunk"/>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The bytes; none at the end of the file.</returns>
    ValueTask<Result<ReadOnlyMemory<byte>>> ReadExportAsync(VideoExportHandle handle, long offset, int count, CancellationToken ct);

    /// <summary>Sets a bookmark in the recording.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="at">The time.</param>
    /// <param name="duration">How long the marked part is, if it is more than a moment.</param>
    /// <param name="text">The text.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success, or why not.</returns>
    ValueTask<Result> CreateBookmarkAsync(DeviceHandle camera, DateTimeOffset at, TimeSpan? duration, string text, CancellationToken ct);
}
