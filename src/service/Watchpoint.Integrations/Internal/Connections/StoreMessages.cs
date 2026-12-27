using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Watchpoint.Integrations.Loading.Video;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Integrations.Internal.Connections;

/// <summary>Asks the node that runs a connection for a picture that it stores itself (spec IRT §7.7).</summary>
internal sealed record StoreQuestion(JsonElement Call, JsonElement Note)
{
    public static byte[] Write(VideoMessage call, JsonElement note) =>
        JsonSerializer.SerializeToUtf8Bytes(new StoreQuestion(JsonSerializer.Deserialize(call.Json.Span, StoreJson.Default.JsonElement), note), StoreJson.Default.StoreQuestion);

    public static (VideoMessage Call, JsonElement Note) Read(ReadOnlySpan<byte> json)
    {
        var question = JsonSerializer.Deserialize(json, StoreJson.Default.StoreQuestion) ?? throw new JsonException("The question is null.");
        return (new VideoMessage(JsonSerializer.SerializeToUtf8Bytes(question.Call, StoreJson.Default.JsonElement), default), question.Note);
    }
}

/// <summary>The file, or a refusal.</summary>
internal sealed record StoreAnswer(Guid? File, string? Error, ErrorKind? Kind, Dictionary<string, string>? Args)
{
    public static byte[] Write(Result<FileId> stored) => JsonSerializer.SerializeToUtf8Bytes(
        stored.TryGetValue(out var file, out var error)
            ? new StoreAnswer(file.Value, null, null, null)
            : new StoreAnswer(null, error.Code.Value, error.Kind, error.Args.ToDictionary(a => a.Key, a => Convert.ToString(a.Value, CultureInfo.InvariantCulture) ?? string.Empty, StringComparer.Ordinal)),
        StoreJson.Default.StoreAnswer);

    public static Result<FileId> Read(ReadOnlySpan<byte> json)
    {
        var answer = JsonSerializer.Deserialize(json, StoreJson.Default.StoreAnswer) ?? throw new JsonException("The answer is null.");
        return answer.Error is { } code
            ? Kernel.Results.Error.Create(answer.Kind ?? ErrorKind.Unavailable, code, [.. (answer.Args ?? []).Select(a => (a.Key, (object?)a.Value))])
            : FileId.From(answer.File ?? throw new JsonException("The answer is empty."));
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(StoreQuestion))]
[JsonSerializable(typeof(StoreAnswer))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class StoreJson : JsonSerializerContext;
