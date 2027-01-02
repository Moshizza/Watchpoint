using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Watchpoint.Licensing.Format;
using Watchpoint.PushRelay.Web;

namespace Watchpoint.PushRelay.Requests;

/// <summary>A request with everything that its signature is about, read before anything of it is believed.</summary>
internal sealed record ReceivedRequest(string Method, string Path, string Sender, long Milliseconds, byte[] Signature, byte[] Body)
{
    /// <summary>500 messages, each with its encrypted part.</summary>
    public const int LongestBody = 2 * 1024 * 1024;

    private const int LongestSender = 100;

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        NumberHandling = JsonNumberHandling.Strict,
        MaxDepth = 8,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    public static async Task<Outcome<ReceivedRequest>> ReadAsync(HttpRequest request, CancellationToken ct)
    {
        var signature = new byte[65];
        if (request.Headers[PushRelaySignature.SiteHeader] is not [{ Length: > 0 and <= LongestSender } sender]
            || request.Headers[PushRelaySignature.TimeHeader] is not [{ } text]
            || !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds)
            || milliseconds > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            || request.Headers[PushRelaySignature.SignatureHeader] is not [{ } given]
            || !Convert.TryFromBase64String(given, signature, out var length)
            || request.QueryString.HasValue)
        {
            return Problems.SignatureRefused;
        }

        if (request.ContentLength > LongestBody)
        {
            return Problems.TooLong;
        }

        using var body = new MemoryStream();
        var part = new byte[16 * 1024];
        while (await request.Body.ReadAsync(part, ct) is > 0 and var read)
        {
            body.Write(part, 0, read);
            if (body.Length > LongestBody)
            {
                return Problems.TooLong;
            }
        }

        return new ReceivedRequest(request.Method, request.PathBase.Add(request.Path).ToUriComponent(), sender, milliseconds, signature[..length], body.ToArray());
    }

    /// <summary>The body, or <see langword="null"/> when it is not what it should be.</summary>
    public T? Read<T>()
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(Body, _json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public byte[] SignedContent() => PushRelaySignature.Content(Method, Path, Sender, Milliseconds, Body);
}
