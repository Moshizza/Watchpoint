using System.Buffers.Text;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Watchpoint.PushRelay.Push;

/// <summary>The signed tokens with which the relay proves to Apple and Google who it is.</summary>
internal static class Jwt
{
    public static string Create(object header, object claims, Func<byte[], byte[]> sign)
    {
        var content = $"{Part(header)}.{Part(claims)}";
        return $"{content}.{Base64Url.EncodeToString(sign(Encoding.ASCII.GetBytes(content)))}";
    }

    private static string Part(object value) => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(value));
}

/// <summary>Writes what goes to a provider. Arabic stays as it is: written as \u it would need three times the room.</summary>
internal static class ProviderJson
{
    public static readonly JsonSerializerOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    /// <summary>A code of a provider, or <see langword="null"/> when it is anything else than one word.</summary>
    public static string? Code(string? text) => text is { Length: > 0 and <= 60 } && text.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? text : null;

    /// <summary>The body of an answer, or an empty object when it is none or too long.</summary>
    public static async Task<JsonElement> ReadAsync(HttpResponseMessage answer, CancellationToken ct)
    {
        try
        {
            await answer.Content.LoadIntoBufferAsync(64 * 1024, ct);
            using var parsed = JsonDocument.Parse(await answer.Content.ReadAsByteArrayAsync(ct));
            return parsed.RootElement.ValueKind == JsonValueKind.Object ? parsed.RootElement.Clone() : Empty();
        }
        catch (Exception e) when (e is JsonException or HttpRequestException)
        {
            return Empty();
        }
    }

    private static JsonElement Empty() => JsonSerializer.SerializeToElement(new { });
}
