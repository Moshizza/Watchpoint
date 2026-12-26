using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Alarms.Internal.Actions;

/// <summary>
/// <c>Snapshot</c> and <c>Bookmark</c> actions (spec ALM §14): on the cameras named, or on those linked to the source of the alarm when it was raised. Every camera
/// is tried; the first failure is the outcome.
/// </summary>
/// <param name="kind">Which of the two.</param>
/// <param name="identity">The action identity.</param>
/// <param name="resolve">Resolves what does it when first needed (as for commands); <see langword="null"/> makes the kind unavailable.</param>
internal sealed class VideoActionHandler(AlarmActionKind kind, IAlarmActionIdentity identity, Func<IAlarmVideoActions?> resolve) : IAlarmActionHandler
{
    private readonly Lazy<IAlarmVideoActions?> _video = new(resolve);

    /// <inheritdoc />
    public AlarmActionKind Kind => kind;

    /// <inheritdoc />
    public bool Available => identity.Available && _video.Value is not null;

    /// <inheritdoc />
    public async Task<Result> ExecuteAsync(AlarmActionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var invalid = AlarmActionParameters.ParseVideo(request.Action, out var parameters);
        if (invalid is not null || parameters is null)
        {
            return CommandActionHandler.Invalid(invalid);
        }

        var cameras = parameters.Cameras ?? request.Alarm.LinkedCameras;
        if (cameras.Count == 0)
        {
            return Error.Conflict(AlarmErrors.ActionNoCamera, ("alarm", request.Alarm.Id.ToString()));
        }

        var (video, user) = (_video.Value!, await identity.GetAsync(ct).ConfigureAwait(false));
        var results = await Task.WhenAll(cameras.Distinct().Select(camera => kind == AlarmActionKind.Snapshot
            ? video.TakePictureAsync(request.Alarm.Id, camera, user, ct)
            : video.SetBookmarkAsync(request.Alarm.Id, camera, request.At, parameters.Text!, user, ct))).ConfigureAwait(false);
        foreach (var result in results)
        {
            if (!result.IsSuccess)
            {
                return result;
            }
        }

        return Result.Success();
    }
}
