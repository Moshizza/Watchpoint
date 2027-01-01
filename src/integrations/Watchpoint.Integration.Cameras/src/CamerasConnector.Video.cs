using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Cameras;

/// <summary>Video, PTZ and the commands of the cameras (spec C-RTSP §5.4).</summary>
public sealed partial class CamerasConnector : IVideoProvider, ICommandExecutor
{
    /// <inheritdoc />
    public ValueTask<Result<VideoCapabilities>> GetCapabilitiesAsync(DeviceHandle camera, CancellationToken ct) =>
        ValueTask.FromResult(Find(camera) is { } session ? Result.Success(session.Video.Capabilities()) : VideoProviderErrors.NoProviderError());

    /// <inheritdoc />
    public async ValueTask<Result<StreamSource>> GetLiveSourceAsync(DeviceHandle camera, StreamProfile profile, CancellationToken ct)
    {
        if (Find(camera) is not { } session)
        {
            return VideoProviderErrors.NoProviderError();
        }

        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        return await session.Video.LiveAsync(profile, both.Token).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<Result> PtzAsync(DeviceHandle camera, PtzOperation operation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return Find(camera) is { } session ? session.Video.MoveAsync(operation, ct) : ValueTask.FromResult<Result>(VideoProviderErrors.NoProviderError());
    }

    /// <inheritdoc />
    public ValueTask<Result<IReadOnlyList<PtzPreset>>> GetPresetsAsync(DeviceHandle camera, CancellationToken ct) =>
        Find(camera) is { } session ? session.Video.PresetsAsync(ct) : ValueTask.FromResult<Result<IReadOnlyList<PtzPreset>>>(VideoProviderErrors.NoProviderError());

    /// <inheritdoc />
    public ValueTask<Result<VideoSnapshot>> GetSnapshotAsync(DeviceHandle camera, DateTimeOffset? at, CancellationToken ct) =>
        at is not null ? Not<VideoSnapshot>("playback")
        : Find(camera) is { } session ? session.Video.PictureAsync(ct) : ValueTask.FromResult<Result<VideoSnapshot>>(VideoProviderErrors.NoProviderError());

    // A camera without a recorder: there is nothing to play, export or mark.

    /// <inheritdoc />
    public ValueTask<Result<StreamSource>> GetPlaybackSourceAsync(DeviceHandle camera, DateTimeOffset start, double speed, CancellationToken ct) => Not<StreamSource>("playback");

    /// <inheritdoc />
    public ValueTask<Result<RecordingTimeline>> GetTimelineAsync(DeviceHandle camera, DateTimeOffset from, DateTimeOffset until, CancellationToken ct) => Not<RecordingTimeline>("playback");

    /// <inheritdoc />
    public ValueTask<Result<VideoExportHandle>> StartExportAsync(VideoExportRequest request, CancellationToken ct) => Not<VideoExportHandle>("export");

    /// <inheritdoc />
    public ValueTask<Result<VideoExportStatus>> GetExportStatusAsync(VideoExportHandle handle, CancellationToken ct) => Not<VideoExportStatus>("export");

    /// <inheritdoc />
    public ValueTask<Result<ReadOnlyMemory<byte>>> ReadExportAsync(VideoExportHandle handle, long offset, int count, CancellationToken ct) => Not<ReadOnlyMemory<byte>>("export");

    /// <inheritdoc />
    public ValueTask<Result> CreateBookmarkAsync(DeviceHandle camera, DateTimeOffset at, TimeSpan? duration, string text, CancellationToken ct) =>
        ValueTask.FromResult<Result>(VideoProviderErrors.UnsupportedError("bookmarks"));

    /// <inheritdoc />
    public async ValueTask<ConnectorCommandResult> ExecuteAsync(ConnectorCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        PtzOperation? operation = command.Command switch
        {
            "ptz.home" => new PtzOperation.Home(),
            "ptz.gotoPreset" when command.Arguments.TryGetValue("preset", out var preset) && preset.Kind == WpValueKind.String => new PtzOperation.GotoPreset(preset.AsString()),
            _ => null,
        };
        if (operation is null && command.Command != "health.refresh")
        {
            return ConnectorCommandResult.NotSupported();
        }

        if (Find(command.Target) is not { } session)
        {
            return ConnectorCommandResult.Failed(FailureCategory.InvalidState, ConnectorMessage.Of(CamerasMessages.CameraUnknown));
        }

        if (operation is null)
        {
            // What the camera is like is its state, not the success of the command.
            using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
            await session.RoundAsync(command.Priority, lookAtStream: true, report: true, both.Token).ConfigureAwait(false);
            session.Report();
            return ConnectorCommandResult.Succeeded();
        }

        var moved = await session.Video.MoveAsync(operation, ct).ConfigureAwait(false);
        return moved.IsSuccess ? ConnectorCommandResult.Succeeded() : moved.Error.Code.Value switch
        {
            VideoProviderErrors.Unsupported => ConnectorCommandResult.NotSupported(),
            VideoProviderErrors.Offline => ConnectorCommandResult.Failed(FailureCategory.DeviceOffline, ConnectorMessage.Of(CamerasMessages.CameraOffline)),
            VideoProviderErrors.SignInRefused => ConnectorCommandResult.Failed(FailureCategory.AuthenticationFailed,
                ConnectorMessage.Of(CamerasMessages.PasswordNotSent, ("camera", session.Camera.Name), ("minutes", moved.Error.Args["minutes"]))),
            VideoProviderErrors.PresetNotFound => ConnectorCommandResult.Failed(FailureCategory.InvalidState, ConnectorMessage.Of(CamerasMessages.PresetNotFound)),
            _ => ConnectorCommandResult.Failed(FailureCategory.RefusedBySystem, ConnectorMessage.Of(CamerasMessages.MoveRefused)),
        };
    }

    private CameraSession? Find(DeviceHandle camera)
    {
        ArgumentNullException.ThrowIfNull(camera);
        return camera.Key.ServerNativeId == ServerNativeId ? _cameras.GetValueOrDefault(camera.Key.NativeId) : null;
    }

    private static ValueTask<Result<T>> Not<T>(string feature) => ValueTask.FromResult<Result<T>>(VideoProviderErrors.UnsupportedError(feature));
}
