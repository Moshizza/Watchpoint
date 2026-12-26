using System.Text;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Integrations.Testing;

/// <summary>A video provider with fixed answers that remembers what it was asked (VID §5), for every way a call can take.</summary>
public class ScriptedVideoProvider : IVideoProvider
{
    /// <summary>The password of the streams: it must appear nowhere else.</summary>
    public const string Password = "c@m3ra:S3cret/?#";

    public static readonly DateTimeOffset T0 = new(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);

    public List<string> Calls { get; } = [];

    public DeviceHandle? LastCamera { get; private set; }

    /// <summary>Gets or sets what every method answers instead.</summary>
    public Error? Refusal { get; set; }

    /// <summary>Gets or sets what runs before every answer.</summary>
    public Func<CancellationToken, Task> Before { get; set; } = _ => Task.CompletedTask;

    /// <summary>Gets or sets the picture.</summary>
    public byte[] Picture { get; set; } = [0xFF, 0xD8, 0xFF];

    /// <summary>Gets or sets a value indicating whether a part of an export is longer than asked for.</summary>
    public bool ReadsTooMuch { get; set; }

    public static VideoCapabilities Capabilities { get; } = new()
    {
        Live = true, SubStream = true, Playback = true, PlaybackSpeeds = [0.5, 4], Ptz = PtzFeatures.ContinuousMove | PtzFeatures.Presets, ExportFormats = ["video/mp4"], Bookmarks = true,
    };

    public static byte[] Export { get; } = Encoding.ASCII.GetBytes("0123456789");

    public ValueTask<Result<VideoCapabilities>> GetCapabilitiesAsync(DeviceHandle camera, CancellationToken ct) => AnswerAsync("capabilities", camera, Capabilities, ct);

    public ValueTask<Result<StreamSource>> GetLiveSourceAsync(DeviceHandle camera, StreamProfile profile, CancellationToken ct) =>
        AnswerAsync($"live {profile}", camera, new StreamSource(new Uri("rtsps://10.0.0.5:322/live?token=t%2Bk"), new StreamCredentials("viewer", Password), T0.AddMinutes(1), "h264", true), ct);

    public ValueTask<Result<StreamSource>> GetPlaybackSourceAsync(DeviceHandle camera, DateTimeOffset start, double speed, CancellationToken ct) =>
        AnswerAsync(FormattableString.Invariant($"playback {start:O} {speed}"), camera, new StreamSource(new Uri("http://10.0.0.5/play"), null, null, null, false), ct);

    public ValueTask<Result<RecordingTimeline>> GetTimelineAsync(DeviceHandle camera, DateTimeOffset from, DateTimeOffset until, CancellationToken ct) =>
        AnswerAsync($"timeline {from:O} {until:O}", camera, new RecordingTimeline([new(from, until)], [], [new(from, TimeSpan.FromSeconds(5), "Porte forcée"), new(until, null, "x")]), ct);

    public async ValueTask<Result> PtzAsync(DeviceHandle camera, PtzOperation operation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return await AnswerAsync(operation.ToString(), camera, 0, ct) is { IsSuccess: false } failed ? failed.Error : Result.Success();
    }

    public ValueTask<Result<IReadOnlyList<PtzPreset>>> GetPresetsAsync(DeviceHandle camera, CancellationToken ct) =>
        AnswerAsync<IReadOnlyList<PtzPreset>>("presets", camera, [new("1", "Entrée"), new("2", "بوابة")], ct);

    public ValueTask<Result<VideoSnapshot>> GetSnapshotAsync(DeviceHandle camera, DateTimeOffset? at, CancellationToken ct) =>
        AnswerAsync($"snapshot {at:O}", camera, new VideoSnapshot(Picture, "image/jpeg", at ?? T0), ct);

    public ValueTask<Result<VideoExportHandle>> StartExportAsync(VideoExportRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return AnswerAsync($"export {request.Cameras.Count} {request.From:O} {request.To:O} {request.Format} {request.Password}", request.Cameras[0], new VideoExportHandle("e-1"), ct);
    }

    public ValueTask<Result<VideoExportStatus>> GetExportStatusAsync(VideoExportHandle handle, CancellationToken ct) =>
        AnswerAsync($"status {handle?.Id}", null, new VideoExportStatus(VideoExportState.Failed, 0.25, 10, "video/mp4", ConnectorMessage.Of("exportFailed", ("disk", "D"))), ct);

    public ValueTask<Result<ReadOnlyMemory<byte>>> ReadExportAsync(VideoExportHandle handle, long offset, int count, CancellationToken ct) =>
        AnswerAsync($"read {handle?.Id} {offset} {count}", null, (ReadOnlyMemory<byte>)Export.AsMemory((int)offset, ReadsTooMuch ? Export.Length - (int)offset : Math.Min(count, Export.Length - (int)offset)), ct);

    public async ValueTask<Result> CreateBookmarkAsync(DeviceHandle camera, DateTimeOffset at, TimeSpan? duration, string text, CancellationToken ct) =>
        await AnswerAsync($"bookmark {at:O} {duration} {text}", camera, 0, ct) is { IsSuccess: false } failed ? failed.Error : Result.Success();

    private async ValueTask<Result<T>> AnswerAsync<T>(string call, DeviceHandle? camera, T answer, CancellationToken ct)
    {
        Calls.Add(call);
        LastCamera = camera;
        await Before(ct);
        return Refusal is { } refusal ? refusal : Result.Success(answer);
    }
}
