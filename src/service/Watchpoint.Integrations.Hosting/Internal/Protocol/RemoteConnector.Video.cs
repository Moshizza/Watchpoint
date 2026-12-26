using Google.Protobuf;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Integrations.Loading.Video;
using Watchpoint.Kernel.Results;
using DeviceHandle = Watchpoint.Integration.Abstractions.Model.DeviceHandle;

namespace Watchpoint.Integrations.Hosting.Internal.Protocol;

/// <summary>The video calls of a connector in an integration host (VID §5): one request with the encoding of <see cref="VideoCalls"/>.</summary>
internal sealed partial class RemoteConnector : IVideoProvider
{
    private IVideoProvider Video => field ??= VideoCalls.Remote(async (call, ct) =>
    {
        var request = new Request { Video = new() { Json = UnsafeByteOperations.UnsafeWrap(call.Json), Data = UnsafeByteOperations.UnsafeWrap(call.Data) } };
        var answer = (await CallAsync(request, ct).ConfigureAwait(false)).Video;
        return new(answer.Json.Memory, answer.Data.Memory);
    });

    public ValueTask<Result<VideoCapabilities>> GetCapabilitiesAsync(DeviceHandle camera, CancellationToken ct) => Video.GetCapabilitiesAsync(camera, ct);

    public ValueTask<Result<StreamSource>> GetLiveSourceAsync(DeviceHandle camera, StreamProfile profile, CancellationToken ct) => Video.GetLiveSourceAsync(camera, profile, ct);

    public ValueTask<Result<StreamSource>> GetPlaybackSourceAsync(DeviceHandle camera, DateTimeOffset start, double speed, CancellationToken ct) =>
        Video.GetPlaybackSourceAsync(camera, start, speed, ct);

    public ValueTask<Result<RecordingTimeline>> GetTimelineAsync(DeviceHandle camera, DateTimeOffset from, DateTimeOffset until, CancellationToken ct) =>
        Video.GetTimelineAsync(camera, from, until, ct);

    public ValueTask<Result> PtzAsync(DeviceHandle camera, PtzOperation operation, CancellationToken ct) => Video.PtzAsync(camera, operation, ct);

    public ValueTask<Result<IReadOnlyList<PtzPreset>>> GetPresetsAsync(DeviceHandle camera, CancellationToken ct) => Video.GetPresetsAsync(camera, ct);

    public ValueTask<Result<VideoSnapshot>> GetSnapshotAsync(DeviceHandle camera, DateTimeOffset? at, CancellationToken ct) => Video.GetSnapshotAsync(camera, at, ct);

    public ValueTask<Result<VideoExportHandle>> StartExportAsync(VideoExportRequest request, CancellationToken ct) => Video.StartExportAsync(request, ct);

    public ValueTask<Result<VideoExportStatus>> GetExportStatusAsync(VideoExportHandle handle, CancellationToken ct) => Video.GetExportStatusAsync(handle, ct);

    public ValueTask<Result<ReadOnlyMemory<byte>>> ReadExportAsync(VideoExportHandle handle, long offset, int count, CancellationToken ct) =>
        Video.ReadExportAsync(handle, offset, count, ct);

    public ValueTask<Result> CreateBookmarkAsync(DeviceHandle camera, DateTimeOffset at, TimeSpan? duration, string text, CancellationToken ct) =>
        Video.CreateBookmarkAsync(camera, at, duration, text, ct);
}
