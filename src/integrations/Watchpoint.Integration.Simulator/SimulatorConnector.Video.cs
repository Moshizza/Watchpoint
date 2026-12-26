using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Simulator.Video;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Simulator;

/// <summary>The video of the simulator (C-SIM §6.7): the same in both modes, because the connector makes the pictures itself.</summary>
public sealed partial class SimulatorConnector : IVideoProvider
{
    private SimulatedCameras? _cameras;

    internal SimulatedCameras Cameras => _cameras ?? throw new InvalidOperationException("The connector is not initialized.");

    public ValueTask<Result<VideoCapabilities>> GetCapabilitiesAsync(DeviceHandle camera, CancellationToken ct) => Cameras.GetCapabilitiesAsync(camera, ct);

    public ValueTask<Result<StreamSource>> GetLiveSourceAsync(DeviceHandle camera, StreamProfile profile, CancellationToken ct) => Cameras.GetLiveSourceAsync(camera, profile, ct);

    public ValueTask<Result<StreamSource>> GetPlaybackSourceAsync(DeviceHandle camera, DateTimeOffset start, double speed, CancellationToken ct) =>
        Cameras.GetPlaybackSourceAsync(camera, start, speed, ct);

    public ValueTask<Result<RecordingTimeline>> GetTimelineAsync(DeviceHandle camera, DateTimeOffset from, DateTimeOffset until, CancellationToken ct) =>
        Cameras.GetTimelineAsync(camera, from, until, ct);

    public ValueTask<Result> PtzAsync(DeviceHandle camera, PtzOperation operation, CancellationToken ct) => Cameras.PtzAsync(camera, operation, ct);

    public ValueTask<Result<IReadOnlyList<PtzPreset>>> GetPresetsAsync(DeviceHandle camera, CancellationToken ct) => Cameras.GetPresetsAsync(camera, ct);

    public ValueTask<Result<VideoSnapshot>> GetSnapshotAsync(DeviceHandle camera, DateTimeOffset? at, CancellationToken ct) => Cameras.GetSnapshotAsync(camera, at, ct);

    public ValueTask<Result<VideoExportHandle>> StartExportAsync(VideoExportRequest request, CancellationToken ct) => Cameras.StartExportAsync(request, ct);

    public ValueTask<Result<VideoExportStatus>> GetExportStatusAsync(VideoExportHandle handle, CancellationToken ct) => Cameras.GetExportStatusAsync(handle, ct);

    public ValueTask<Result<ReadOnlyMemory<byte>>> ReadExportAsync(VideoExportHandle handle, long offset, int count, CancellationToken ct) =>
        Cameras.ReadExportAsync(handle, offset, count, ct);

    public ValueTask<Result> CreateBookmarkAsync(DeviceHandle camera, DateTimeOffset at, TimeSpan? duration, string text, CancellationToken ct) =>
        Cameras.CreateBookmarkAsync(camera, at, duration, text, ct);

    /// <summary>The PTZ commands, which both modes answer here: the positions of the cameras are the connector's.</summary>
    private ConnectorCommandResult? ExecutePtz(ConnectorCommand command)
    {
        PtzOperation operation;
        switch (command.Command)
        {
            case "ptz.home":
                operation = new PtzOperation.Home();
                break;
            case "ptz.gotoPreset" when command.Arguments.TryGetValue("preset", out var preset) && preset.Kind == WpValueKind.String:
                operation = new PtzOperation.GotoPreset(preset.AsString());
                break;
            default:
                return null;
        }

        var moved = Cameras.Ptz(command.Target.Key.NativeId, operation);
        return moved.IsSuccess ? ConnectorCommandResult.Succeeded() : moved.Error.Code.Value switch
        {
            VideoProviderErrors.Offline => ConnectorCommandResult.Failed(FailureCategory.DeviceOffline, ConnectorMessage.Of("errors.offline")),
            VideoProviderErrors.PresetNotFound => ConnectorCommandResult.Failed(FailureCategory.InvalidState, ConnectorMessage.Of("errors.presetNotFound")),
            _ => ConnectorCommandResult.NotSupported(),
        };
    }

    private bool IsOnline(string nativeId) => _embeddedTransport?.Site.GetDeviceState(nativeId) is not { IsOnline: false };
}
