using System.Text.Json;
using System.Text.Json.Serialization;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Integrations.Loading.Video;

/// <summary>The calls of <see cref="IVideoProvider"/>.</summary>
internal enum VideoMethod
{
    Capabilities,
    Live,
    Playback,
    Timeline,
    Ptz,
    Presets,
    Snapshot,
    StartExport,
    ExportStatus,
    ReadExport,
    Bookmark,
}

/// <summary>A call: the method and the arguments it has.</summary>
internal sealed record VideoCall(VideoMethod Method, DeviceKey? Camera)
{
    public StreamProfile? Profile { get; init; }

    public DateTimeOffset? At { get; init; }

    public DateTimeOffset? Until { get; init; }

    public double? Speed { get; init; }

    public TimeSpan? Duration { get; init; }

    public string? Text { get; init; }

    public VideoPtzCall? Ptz { get; init; }

    public VideoExportCall? Export { get; init; }

    public string? Handle { get; init; }

    public long? Offset { get; init; }

    public int? Count { get; init; }

    [JsonIgnore]
    public DateTimeOffset TheTime => At ?? throw VideoCalls.Missing(nameof(At));

    [JsonIgnore]
    public VideoExportHandle TheExport => new(Handle ?? throw VideoCalls.Missing(nameof(Handle)));
}

/// <summary>A <see cref="VideoExportRequest"/> with the keys of the cameras.</summary>
internal sealed record VideoExportCall(IReadOnlyList<DeviceKey> Cameras, DateTimeOffset From, DateTimeOffset To, string Format, string? Password);

/// <summary>The kinds of <see cref="PtzOperation"/>.</summary>
internal enum VideoPtzKind
{
    ContinuousMove,
    Stop,
    GotoPreset,
    Home,
    ClickToCentre,
    AreaZoom,
    Focus,
    Iris,
}

/// <summary>A <see cref="PtzOperation"/> as its kind and its numbers.</summary>
internal sealed record VideoPtzCall(VideoPtzKind Kind, IReadOnlyList<double> Values, string? Preset = null, TimeSpan? Limit = null)
{
    public static VideoPtzCall Of(PtzOperation operation) => operation switch
    {
        PtzOperation.ContinuousMove m => new(VideoPtzKind.ContinuousMove, [m.Pan, m.Tilt, m.Zoom], Limit: m.Limit),
        PtzOperation.Stop => new(VideoPtzKind.Stop, []),
        PtzOperation.GotoPreset p => new(VideoPtzKind.GotoPreset, [], p.PresetId),
        PtzOperation.Home => new(VideoPtzKind.Home, []),
        PtzOperation.ClickToCentre c => new(VideoPtzKind.ClickToCentre, c.ZoomFactor is { } zoom ? [c.X, c.Y, zoom] : [c.X, c.Y]),
        PtzOperation.AreaZoom a => new(VideoPtzKind.AreaZoom, [a.X, a.Y, a.Width, a.Height]),
        PtzOperation.Focus f => new(VideoPtzKind.Focus, [f.Speed]),
        PtzOperation.Iris i => new(VideoPtzKind.Iris, [i.Speed]),
        _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, "Unknown PTZ operation."),
    };

    public PtzOperation ToModel() => (Kind, Values) switch
    {
        (VideoPtzKind.ContinuousMove, [var pan, var tilt, var zoom]) when Limit is { } limit => new PtzOperation.ContinuousMove(pan, tilt, zoom, limit),
        (VideoPtzKind.Stop, []) => new PtzOperation.Stop(),
        (VideoPtzKind.GotoPreset, []) when Preset is { } preset => new PtzOperation.GotoPreset(preset),
        (VideoPtzKind.Home, []) => new PtzOperation.Home(),
        (VideoPtzKind.ClickToCentre, [var x, var y]) => new PtzOperation.ClickToCentre(x, y, null),
        (VideoPtzKind.ClickToCentre, [var x, var y, var zoom]) => new PtzOperation.ClickToCentre(x, y, zoom),
        (VideoPtzKind.AreaZoom, [var x, var y, var width, var height]) => new PtzOperation.AreaZoom(x, y, width, height),
        (VideoPtzKind.Focus, [var speed]) => new PtzOperation.Focus(speed),
        (VideoPtzKind.Iris, [var speed]) => new PtzOperation.Iris(speed),
        _ => throw new JsonException($"The PTZ call {Kind} does not have the right values."),
    };
}

/// <summary>The status of an export.</summary>
internal sealed record VideoExportAnswer(VideoExportState State, double? Progress, long? Bytes, string? ContentType, string? MessageKey, Dictionary<string, string>? MessageArgs)
{
    public VideoExportStatus ToModel() => new(State, Progress, Bytes, ContentType,
        MessageKey is { } key ? new ConnectorMessage(key, (MessageArgs ?? []).ToDictionary(a => a.Key, a => (object?)a.Value, StringComparer.Ordinal)) : null);
}

/// <summary>An answer: a refusal, or what the method returns.</summary>
internal sealed record VideoAnswer
{
    public string? Error { get; init; }

    public ErrorKind? Kind { get; init; }

    public Dictionary<string, string>? Args { get; init; }

    public VideoCapabilities? Capabilities { get; init; }

    public StreamSource? Source { get; init; }

    public RecordingTimeline? Timeline { get; init; }

    public IReadOnlyList<PtzPreset>? Presets { get; init; }

    public string? ContentType { get; init; }

    public DateTimeOffset? At { get; init; }

    public string? Handle { get; init; }

    public VideoExportAnswer? Export { get; init; }

    public static VideoAnswer Of(Error error) => new() { Error = error.Code.Value, Kind = error.Kind, Args = VideoCalls.Scalars(error.Args) };

    public Error? Failure() =>
        Error is { } code ? Kernel.Results.Error.Create(Kind ?? ErrorKind.Unavailable, code, [.. (Args ?? []).Select(a => (a.Key, (object?)a.Value))]) : null;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(VideoCall))]
[JsonSerializable(typeof(VideoAnswer))]
internal sealed partial class VideoCallJson : JsonSerializerContext;
