using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Video.Contracts;

/// <summary>Pictures and bookmarks of cameras (spec VID §10), for people and for the actions of alarms.</summary>
public interface IVideoPictureService
{
    /// <summary>Takes a picture and stores it.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="at">A time in the recording, or <see langword="null"/> for now.</param>
    /// <param name="requester">Who asks: a person, or the identity of the alarm actions.</param>
    /// <param name="alarm">The alarm the picture belongs to and goes with; <see langword="null"/> for a person.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The file.</returns>
    Task<Result<FileInfo>> TakeAsync(DeviceId camera, DateTimeOffset? at, VideoRequester requester, AlarmId? alarm, CancellationToken ct);

    /// <summary>Sets a bookmark in the recording.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="at">The time.</param>
    /// <param name="duration">How long the marked part is, 2 h at most; <see langword="null"/> for a moment.</param>
    /// <param name="text">1 to 500 characters.</param>
    /// <param name="requester">Who asks.</param>
    /// <param name="alarm">The alarm it is for; <see langword="null"/> for a person.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success, or why not.</returns>
    Task<Result> MarkAsync(DeviceId camera, DateTimeOffset at, TimeSpan? duration, string text, VideoRequester requester, AlarmId? alarm, CancellationToken ct);
}
