using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Alarms.Contracts;

/// <summary>What the actions <c>Snapshot</c> and <c>Bookmark</c> of an alarm do (spec ALM §14); the host gives it when there is video.</summary>
public interface IAlarmVideoActions
{
    /// <summary>Takes a picture of a camera for an alarm. It goes with the alarm.</summary>
    /// <param name="alarm">The alarm.</param>
    /// <param name="camera">The camera.</param>
    /// <param name="identity">The identity of the alarm actions, whose rights count.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success, or why there is no picture.</returns>
    Task<Result> TakePictureAsync(AlarmId alarm, DeviceId camera, UserId identity, CancellationToken ct);

    /// <summary>Sets a bookmark in the recording of a camera.</summary>
    /// <param name="alarm">The alarm.</param>
    /// <param name="camera">The camera.</param>
    /// <param name="at">The time.</param>
    /// <param name="text">The text.</param>
    /// <param name="identity">The identity of the alarm actions, whose rights count.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success, or why not.</returns>
    Task<Result> SetBookmarkAsync(AlarmId alarm, DeviceId camera, DateTimeOffset at, string text, UserId identity, CancellationToken ct);
}
