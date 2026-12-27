using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Video.Internal.Gateway;
using Watchpoint.Video.Internal.Streams;

namespace Watchpoint.Video.Internal.Pictures;

/// <summary>
/// A picture out of the live stream, for a camera whose system gives none (spec VID §10). go2rtc takes the next whole picture and gives it to FFmpeg through a pipe, with arguments of its
/// own: neither an address nor anything of a request is among them.
/// </summary>
internal sealed class Frames(StreamBroker broker, IGatewayClient gateway, IGatewayFiles files, TimeProvider time) : IDisposable
{
    /// <summary>The most pictures of this node at a time: each starts FFmpeg.</summary>
    public const int MaxAtOnce = 4;

    /// <summary>How long one takes at most, the wait for its turn included.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _turns = new(MaxAtOnce, MaxAtOnce);
    private readonly Lock _lock = new();
    private readonly Dictionary<DeviceId, Task<Result<VideoSnapshot>>> _taking = [];

    /// <summary>Gets a value indicating whether this node has the programs for it.</summary>
    public bool Available => files is { Installed: true, HasDecoder: true };

    public void Dispose() => _turns.Dispose();

    /// <summary>Takes a picture. Who asks while one of the same camera is taken gets that one.</summary>
    /// <param name="camera">The camera.</param>
    /// <returns>The picture, a JPEG.</returns>
    public Task<Result<VideoSnapshot>> TakeAsync(DeviceId camera)
    {
        lock (_lock)
        {
            return _taking.TryGetValue(camera, out var one) ? one : _taking[camera] = Task.Run(() => TakeOneAsync(camera));
        }
    }

    private async Task<Result<VideoSnapshot>> TakeOneAsync(DeviceId camera)
    {
        using var late = new CancellationTokenSource(Limit, time);
        try
        {
            await _turns.WaitAsync(late.Token).ConfigureAwait(false);
            try
            {
                return await ReadAsync(camera, late.Token).ConfigureAwait(false);
            }
            finally
            {
                _turns.Release();
            }
        }
        catch (OperationCanceledException) when (late.IsCancellationRequested)
        {
            return VideoProviderErrors.SourceFailedError();
        }
        finally
        {
            lock (_lock)
            {
                _taking.Remove(camera);
            }
        }
    }

    private async Task<Result<VideoSnapshot>> ReadAsync(DeviceId camera, CancellationToken ct)
    {
        LiveStream? stream;
        do
        {
            if (!(await broker.GetAsync(camera, StreamProfile.Main, ct).ConfigureAwait(false)).TryGetValue(out stream, out var error))
            {
                return error;
            }
        }
        while (!broker.TryCount(stream, 1));

        try
        {
            if (!(await gateway.FrameAsync(stream.Name, VideoSnapshot.MaxBytes, ct).ConfigureAwait(false)).TryGetValue(out var image, out var error))
            {
                return error;
            }

            return image.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? new VideoSnapshot(image, "image/jpeg", time.GetUtcNow()) : VideoProviderErrors.SourceFailedError();
        }
        finally
        {
            broker.TryCount(stream, -1);
        }
    }
}
