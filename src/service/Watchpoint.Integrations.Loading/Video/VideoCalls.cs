using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Kernel.Json;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Integrations.Loading.Video;

/// <summary>A call of a video provider, or its answer, on the way to another process (spec VID §5): JSON, and a file beside it.</summary>
/// <param name="Json">The call or the answer. It can hold the password of a stream: never logged.</param>
/// <param name="Data">A picture or a part of an export; empty otherwise.</param>
public readonly record struct VideoMessage(ReadOnlyMemory<byte> Json, ReadOnlyMemory<byte> Data)
{
    /// <summary>Returns the sizes only.</summary>
    /// <returns>The text.</returns>
    public override string ToString() => $"{nameof(VideoMessage)} {{ {Json.Length}, {Data.Length} }}";
}

/// <summary>The one encoding of <see cref="IVideoProvider"/> calls, for integration hosts (IHO §5) and between the nodes of a cluster.</summary>
public static class VideoCalls
{
    private static readonly JsonSerializerOptions _json = WatchpointJson.Create(JsonProfile.Document, VideoCallJson.Default);

    /// <summary>Runs a call on the provider and encodes the answer.</summary>
    /// <param name="provider">The provider.</param>
    /// <param name="cameras">The devices of the connection: calls name a camera by its key.</param>
    /// <param name="call">The call.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The answer.</returns>
    /// <exception cref="JsonException">The call cannot be read.</exception>
    public static async ValueTask<VideoMessage> ServeAsync(IVideoProvider provider, IDeviceMap cameras, VideoMessage call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(cameras);
        var c = Read<VideoCall>(call.Json);
        IReadOnlyList<DeviceKey> keys = c.Method switch
        {
            VideoMethod.StartExport => (c.Export ?? throw Missing(nameof(c.Export))).Cameras,
            VideoMethod.ExportStatus or VideoMethod.ReadExport => [],
            _ => [c.Camera ?? throw Missing(nameof(c.Camera))],
        };
        var handles = new List<DeviceHandle>(keys.Count);
        foreach (var key in keys)
        {
            if (!cameras.TryGet(key, out var handle))
            {
                return Answer(VideoProviderErrors.NoProviderError());
            }

            handles.Add(handle);
        }

        switch (c.Method)
        {
            case VideoMethod.Capabilities:
                return Answer(await provider.GetCapabilitiesAsync(handles[0], ct).ConfigureAwait(false), (a, v) => a with { Capabilities = v });
            case VideoMethod.Live:
                return Answer(await provider.GetLiveSourceAsync(handles[0], c.Profile ?? StreamProfile.Auto, ct).ConfigureAwait(false), (a, v) => a with { Source = v });
            case VideoMethod.Playback:
                return Answer(await provider.GetPlaybackSourceAsync(handles[0], c.TheTime, c.Speed ?? 1, ct).ConfigureAwait(false), (a, v) => a with { Source = v });
            case VideoMethod.Timeline:
                return Answer(await provider.GetTimelineAsync(handles[0], c.TheTime, c.Until ?? throw Missing(nameof(c.Until)), ct).ConfigureAwait(false), (a, v) => a with { Timeline = v });
            case VideoMethod.Ptz:
                return Answer(await provider.PtzAsync(handles[0], (c.Ptz ?? throw Missing(nameof(c.Ptz))).ToModel(), ct).ConfigureAwait(false));
            case VideoMethod.Presets:
                return Answer(await provider.GetPresetsAsync(handles[0], ct).ConfigureAwait(false), (a, v) => a with { Presets = v });
            case VideoMethod.Snapshot:
                var picture = await provider.GetSnapshotAsync(handles[0], c.At, ct).ConfigureAwait(false);
                if (picture.IsSuccess && picture.Value.Image.Length > VideoSnapshot.MaxBytes)
                {
                    // Here, beside the connector: it must not travel first.
                    picture = VideoProviderErrors.PictureTooLargeError();
                }

                return Answer(picture, (a, v) => a with { ContentType = v.ContentType, At = v.At }) with { Data = picture.IsSuccess ? picture.Value.Image : default };
            case VideoMethod.StartExport:
                return Answer(await provider.StartExportAsync(new(handles, c.Export!.From, c.Export.To, c.Export.Format, c.Export.Password), ct).ConfigureAwait(false), (a, v) => a with { Handle = v.Id });
            case VideoMethod.ExportStatus:
                return Answer(await provider.GetExportStatusAsync(c.TheExport, ct).ConfigureAwait(false),
                    (a, v) => a with { Export = new VideoExportAnswer(v.State, v.Progress, v.Bytes, v.ContentType, v.Message?.Key, Scalars(v.Message?.Args)) });
            case VideoMethod.ReadExport:
                var count = Math.Clamp(c.Count ?? VideoExportStatus.MaxChunk, 1, VideoExportStatus.MaxChunk);
                var part = await provider.ReadExportAsync(c.TheExport, c.Offset ?? 0, count, ct).ConfigureAwait(false);
                if (part.IsSuccess && part.Value.Length > count)
                {
                    part = VideoProviderErrors.SourceFailedError();
                }

                return Answer(part, (a, _) => a) with { Data = part.IsSuccess ? part.Value : default };
            case VideoMethod.Bookmark:
                return Answer(await provider.CreateBookmarkAsync(handles[0], c.TheTime, c.Duration, c.Text ?? string.Empty, ct).ConfigureAwait(false));
            default:
                throw new JsonException("Unknown video call.");
        }
    }

    /// <summary>A move of a camera as a call.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="operation">The operation.</param>
    /// <returns>The call.</returns>
    public static VideoMessage Move(DeviceKey camera, PtzOperation operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return Write(new VideoCall(VideoMethod.Ptz, camera) { Ptz = VideoPtzCall.Of(operation) });
    }

    /// <summary>Reads a call that moves a camera: only its lock may pass it on (spec VID §7).</summary>
    /// <param name="call">The call.</param>
    /// <returns>The camera and the operation, or <see langword="null"/> for any other call.</returns>
    /// <exception cref="JsonException">The call cannot be read.</exception>
    public static (DeviceKey Camera, PtzOperation Operation)? MoveOf(VideoMessage call) =>
        Read<VideoCall>(call.Json) is { Method: VideoMethod.Ptz } move
            ? (move.Camera ?? throw Missing(nameof(move.Camera)), (move.Ptz ?? throw Missing(nameof(move.Ptz))).ToModel())
            : null;

    /// <summary>A picture as a call.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="at">A time in the recording, or <see langword="null"/> for now.</param>
    /// <returns>The call.</returns>
    public static VideoMessage Picture(DeviceKey camera, DateTimeOffset? at) => Write(new VideoCall(VideoMethod.Snapshot, camera) { At = at });

    /// <summary>Reads the picture of an answer.</summary>
    /// <param name="answer">The answer to <see cref="Picture"/>.</param>
    /// <returns>The picture, or the refusal of the provider.</returns>
    /// <exception cref="JsonException">The answer cannot be read.</exception>
    public static Result<VideoSnapshot> PictureOf(VideoMessage answer)
    {
        var read = Read<VideoAnswer>(answer.Json);
        return read.Failure() is { } error ? error : new VideoSnapshot(answer.Data, read.ContentType ?? throw Missing(nameof(read.ContentType)), read.At ?? throw Missing(nameof(read.At)));
    }

    /// <summary>The answer when a call did not reach the provider.</summary>
    /// <param name="error">Why.</param>
    /// <returns>The answer.</returns>
    public static VideoMessage Refuse(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return Write(VideoAnswer.Of(error));
    }

    /// <summary>A provider that lives behind <paramref name="send"/>.</summary>
    /// <param name="send">Takes a call to the process that has the provider, and brings the answer.</param>
    /// <returns>The provider.</returns>
    public static IVideoProvider Remote(Func<VideoMessage, CancellationToken, ValueTask<VideoMessage>> send)
    {
        ArgumentNullException.ThrowIfNull(send);
        return new RemoteProvider(send);
    }

    internal static JsonException Missing(string field) => new($"The video call has no {field}.");

    private static T Read<T>(ReadOnlyMemory<byte> json)
        where T : class => JsonSerializer.Deserialize(json.Span, (JsonTypeInfo<T>)_json.GetTypeInfo(typeof(T))) ?? throw new JsonException("The video message is null.");

    private static VideoMessage Write<T>(T value) =>
        new(JsonSerializer.SerializeToUtf8Bytes(value, (JsonTypeInfo<T>)_json.GetTypeInfo(typeof(T))), default);

    private static VideoMessage Answer(Result result) => Write(result.IsSuccess ? new VideoAnswer() : VideoAnswer.Of(result.Error));

    private static VideoMessage Answer<T>(Result<T> result, Func<VideoAnswer, T, VideoAnswer> fill) =>
        Write(result.TryGetValue(out var value, out var error) ? fill(new VideoAnswer(), value) : VideoAnswer.Of(error));

    /// <summary>Arguments as text: what they were for a translation, whatever their type.</summary>
    internal static Dictionary<string, string>? Scalars(IReadOnlyDictionary<string, object?>? args) =>
        args is { Count: > 0 } ? args.ToDictionary(a => a.Key, a => Convert.ToString(a.Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty, StringComparer.Ordinal) : null;

    private sealed class RemoteProvider(Func<VideoMessage, CancellationToken, ValueTask<VideoMessage>> send) : IVideoProvider
    {
        public ValueTask<Result<VideoCapabilities>> GetCapabilitiesAsync(DeviceHandle camera, CancellationToken ct) =>
            CallAsync(new VideoCall(VideoMethod.Capabilities, camera.Key), a => a.Capabilities, ct);

        public ValueTask<Result<StreamSource>> GetLiveSourceAsync(DeviceHandle camera, StreamProfile profile, CancellationToken ct) =>
            CallAsync(new VideoCall(VideoMethod.Live, camera.Key) { Profile = profile }, a => a.Source, ct);

        public ValueTask<Result<StreamSource>> GetPlaybackSourceAsync(DeviceHandle camera, DateTimeOffset start, double speed, CancellationToken ct) =>
            CallAsync(new VideoCall(VideoMethod.Playback, camera.Key) { At = start, Speed = speed }, a => a.Source, ct);

        public ValueTask<Result<RecordingTimeline>> GetTimelineAsync(DeviceHandle camera, DateTimeOffset from, DateTimeOffset until, CancellationToken ct) =>
            CallAsync(new VideoCall(VideoMethod.Timeline, camera.Key) { At = from, Until = until }, a => a.Timeline, ct);

        public ValueTask<Result> PtzAsync(DeviceHandle camera, PtzOperation operation, CancellationToken ct) =>
            CallAsync(new VideoCall(VideoMethod.Ptz, camera.Key) { Ptz = VideoPtzCall.Of(operation) }, ct);

        public ValueTask<Result<IReadOnlyList<PtzPreset>>> GetPresetsAsync(DeviceHandle camera, CancellationToken ct) =>
            CallAsync(new VideoCall(VideoMethod.Presets, camera.Key), a => a.Presets, ct);

        public async ValueTask<Result<VideoSnapshot>> GetSnapshotAsync(DeviceHandle camera, DateTimeOffset? at, CancellationToken ct)
        {
            var (answer, data) = await SendAsync(new VideoCall(VideoMethod.Snapshot, camera.Key) { At = at }, ct).ConfigureAwait(false);
            return answer.Failure() is { } error ? error : new VideoSnapshot(data, answer.ContentType ?? throw Missing(nameof(answer.ContentType)), answer.At ?? throw Missing(nameof(answer.At)));
        }

        public ValueTask<Result<VideoExportHandle>> StartExportAsync(VideoExportRequest request, CancellationToken ct) =>
            CallAsync(new VideoCall(VideoMethod.StartExport, null) { Export = new([.. request.Cameras.Select(c => c.Key)], request.From, request.To, request.Format, request.Password) }, a => a.Handle is { } id ? new VideoExportHandle(id) : null, ct);

        public ValueTask<Result<VideoExportStatus>> GetExportStatusAsync(VideoExportHandle handle, CancellationToken ct) =>
            CallAsync(new VideoCall(VideoMethod.ExportStatus, null) { Handle = handle.Id }, a => a.Export?.ToModel(), ct);

        public async ValueTask<Result<ReadOnlyMemory<byte>>> ReadExportAsync(VideoExportHandle handle, long offset, int count, CancellationToken ct)
        {
            var (answer, data) = await SendAsync(new VideoCall(VideoMethod.ReadExport, null) { Handle = handle.Id, Offset = offset, Count = count }, ct).ConfigureAwait(false);
            return answer.Failure() is { } error ? error : data;
        }

        public ValueTask<Result> CreateBookmarkAsync(DeviceHandle camera, DateTimeOffset at, TimeSpan? duration, string text, CancellationToken ct) =>
            CallAsync(new VideoCall(VideoMethod.Bookmark, camera.Key) { At = at, Duration = duration, Text = text }, ct);

        private async ValueTask<Result> CallAsync(VideoCall call, CancellationToken ct)
        {
            var (answer, _) = await SendAsync(call, ct).ConfigureAwait(false);
            return answer.Failure() is { } error ? error : Result.Success();
        }

        private async ValueTask<Result<T>> CallAsync<T>(VideoCall call, Func<VideoAnswer, T?> read, CancellationToken ct)
            where T : class
        {
            var (answer, _) = await SendAsync(call, ct).ConfigureAwait(false);
            return answer.Failure() is { } error ? error : Result.Success(read(answer) ?? throw new JsonException($"The answer to {call.Method} is empty."));
        }

        private async ValueTask<(VideoAnswer Answer, ReadOnlyMemory<byte> Data)> SendAsync(VideoCall call, CancellationToken ct)
        {
            var message = await send(Write(call), ct).ConfigureAwait(false);
            return (Read<VideoAnswer>(message.Json), message.Data);
        }
    }
}
