using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Loading.Video;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Integrations.Internal.Ptz;

/// <summary>What one node asks the one that runs a connection about a camera.</summary>
internal enum PtzAct
{
    State,
    Move,
    LetGo,
    End,
}

/// <summary>A question about the lock of a camera (spec IRT §7.8). A move is encoded as everywhere else (<see cref="VideoCalls"/>).</summary>
internal sealed record PtzQuestion(PtzAct Act, DeviceKey Camera, PtzCaller? Caller = null, ulong? Lease = null, JsonElement? Call = null, Guid? Source = null)
{
    [JsonIgnore]
    public PtzCaller TheCaller => Caller ?? throw new JsonException("The question has no caller.");

    [JsonIgnore]
    public PtzOperation Operation =>
        Call is { } call && VideoCalls.MoveOf(new VideoMessage(JsonSerializer.SerializeToUtf8Bytes(call, PtzJson.Default.JsonElement), default)) is { } move && move.Camera == Camera
            ? move.Operation
            : throw new JsonException("The question does not say how to move its camera.");

    public static PtzQuestion Move(DeviceKey camera, PtzOperation operation, PtzCaller caller, ulong? lease) =>
        new(PtzAct.Move, camera, caller, lease, JsonSerializer.Deserialize(VideoCalls.Move(camera, operation).Json.Span, PtzJson.Default.JsonElement));

    public static PtzQuestion Read(ReadOnlySpan<byte> json) => JsonSerializer.Deserialize(json, PtzJson.Default.PtzQuestion) ?? throw new JsonException("The question is null.");

    public byte[] Write() => JsonSerializer.SerializeToUtf8Bytes(this, PtzJson.Default.PtzQuestion);
}

/// <summary>The answer: who has the camera, or a refusal.</summary>
internal sealed record PtzAnswer(string? Error, ErrorKind? Kind, Dictionary<string, string>? Args, PtzState? State)
{
    public static byte[] Write(PtzState state) => Write(new PtzAnswer(null, null, null, state));

    public static byte[] Write(Error error) => Write(new PtzAnswer(error.Code.Value, error.Kind,
        error.Args.ToDictionary(a => a.Key, a => Convert.ToString(a.Value, CultureInfo.InvariantCulture) ?? string.Empty, StringComparer.Ordinal), null));

    public static Result<PtzState> Read(ReadOnlySpan<byte> json)
    {
        var answer = JsonSerializer.Deserialize(json, PtzJson.Default.PtzAnswer) ?? throw new JsonException("The answer is null.");
        return answer.Error is { } code
            ? Kernel.Results.Error.Create(answer.Kind ?? ErrorKind.Unavailable, code, [.. (answer.Args ?? []).Select(a => (a.Key, (object?)a.Value))])
            : answer.State ?? throw new JsonException("The answer is empty.");
    }

    private static byte[] Write(PtzAnswer answer) => JsonSerializer.SerializeToUtf8Bytes(answer, PtzJson.Default.PtzAnswer);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PtzQuestion))]
[JsonSerializable(typeof(PtzAnswer))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class PtzJson : JsonSerializerContext;
