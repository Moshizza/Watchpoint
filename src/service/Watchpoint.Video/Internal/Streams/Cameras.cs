using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Loading.Video;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Video.Internal.Streams;

/// <summary>A camera, its connection and the provider there.</summary>
internal sealed record CameraProvider(ConnectionId Connection, DeviceHandle Handle, IVideoProvider Provider);

/// <summary>Finds the provider of a camera.</summary>
internal interface ICameras
{
    /// <summary>Finds a camera.</summary>
    Result<CameraProvider> Find(DeviceId camera);

    /// <summary>Whether a camera is still there and in use: it, and its connection, are enabled.</summary>
    bool IsInUse(DeviceId camera);

    /// <summary>The name of a camera, for people.</summary>
    string? NameOf(DeviceId camera);

    /// <summary>The refusal the caller may see, for what the connector or its connection said.</summary>
    Error Shown(DeviceId camera, Error error);
}

/// <summary>
/// The providers behind the connections of this node (spec VID §5). The answers of a connector are shown as they are only when the node has a text for them:
/// anything else is <c>video.source.failed</c>, without what the connector wrote.
/// </summary>
internal sealed class Cameras(IRegistryReader registry, IConnectionManager connections, IConnectionVideoChannel channel, ILogger<Cameras> logger) : ICameras
{
    private static readonly HashSet<string> _shown = new(StringComparer.Ordinal)
    {
        VideoProviderErrors.NoProvider, VideoProviderErrors.Unsupported, VideoProviderErrors.Offline, VideoProviderErrors.SignInRefused, VideoProviderErrors.SourceFailed,
        VideoProviderErrors.NoRecording, VideoProviderErrors.PictureTooLarge, VideoProviderErrors.PresetNotFound, PtzErrors.Locked,
    };

    public Result<CameraProvider> Find(DeviceId camera)
    {
        if (!registry.GetDevice(camera).TryGetValue(out var device, out var error) || !registry.GetServer(device.ServerId).TryGetValue(out var server, out error))
        {
            return error;
        }

        if (!device.Enabled || device.Orphaned)
        {
            return VideoProviderErrors.NoProviderError();
        }

        var handle = new DeviceHandle(new(server.NativeId, device.NativeId), device.Type.Id.Value, device.Type.Version.ToString(), new Dictionary<string, WpValue>(), []);
        return new CameraProvider(server.ConnectionId, handle, VideoCalls.Remote(async (call, ct) =>
        {
            var answer = await channel.CallAsync(server.ConnectionId, call, ct).ConfigureAwait(false);
            return answer.TryGetValue(out var message, out var refused) ? message : VideoCalls.Refuse(refused);
        }));
    }

    public bool IsInUse(DeviceId camera) =>
        registry.GetDevice(camera).TryGetValue(out var device, out _) && device is { Enabled: true, Orphaned: false }
        && registry.GetServer(device.ServerId).TryGetValue(out var server, out _)
        && connections.Get(server.ConnectionId).TryGetValue(out var connection, out _) && connection.Enabled;

    public string? NameOf(DeviceId camera) => registry.GetDevice(camera).TryGetValue(out var device, out _) ? device.DisplayName?.Default ?? device.VendorName : null;

    public Error Shown(DeviceId camera, Error error)
    {
        if (_shown.Contains(error.Code.Value))
        {
            return error;
        }

        VideoLog.SourceFailed(logger, camera.Value, error.Code.Value);
        return error.Code.Value is IntegrationErrors.ConnectionNotRunning or IntegrationErrors.ConnectionNotFound ? VideoProviderErrors.OfflineError() : VideoProviderErrors.SourceFailedError();
    }
}
