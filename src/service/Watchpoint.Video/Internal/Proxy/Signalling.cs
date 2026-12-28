using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Video.Contracts;

namespace Watchpoint.Video.Internal.Proxy;

/// <summary>A message of the signalling: a kind and a text (spec VID §4).</summary>
/// <param name="Type">The kind.</param>
/// <param name="Value">The text.</param>
internal sealed record SignalMessage(string Type, string Value)
{
    public const string Offer = "webrtc/offer";
    public const string Answer = "webrtc/answer";
    public const string Candidate = "webrtc/candidate";
    public const string Mse = "mse";
    public const string Error = "error";

    /// <summary>Reads a message; <see langword="null"/> when it is none.</summary>
    /// <param name="json">The text.</param>
    /// <returns>The message.</returns>
    public static SignalMessage? Read(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 4 });
            using var message = JsonDocument.ParseValue(ref reader);
            return message.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                ? new SignalMessage(type.GetString()!, root.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : string.Empty)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public byte[] ToBytes()
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("type", Type);
            json.WriteString("value", Value);
            json.WriteEndObject();
        }

        return buffer.ToArray();
    }
}

/// <summary>What the node lets through between a client and go2rtc.</summary>
internal static partial class Signalling
{
    /// <summary>
    /// The offer for go2rtc, or <see langword="null"/> when it is not one of somebody who only watches. The addresses of the client are left out: go2rtc would
    /// send to every one of them, whoever they belong to. It does not need them, the client calls first.
    /// </summary>
    /// <param name="offer">The offer of the client.</param>
    /// <returns>The offer.</returns>
    public static string? CleanOffer(string offer)
    {
        if (!Lines().IsMatch(offer) || !Credentials().IsMatch(offer) || !Password().IsMatch(offer) || !offer.Contains("a=fingerprint:", StringComparison.Ordinal) || !OnlyReceives(offer))
        {
            return null;
        }

        return Candidates().Replace(offer, string.Empty);
    }

    /// <summary>
    /// Whether every medium of an offer only receives. The direction at the medium counts, not the one for the whole session: Firefox writes "sendrecv" there in
    /// every offer. A medium without one would take that of the session, or send by default.
    /// </summary>
    private static bool OnlyReceives(string offer)
    {
        var media = Media().Split(offer).Skip(1).ToList();
        return media.Count > 0 && media.TrueForAll(m => Directions().Matches(m) is { Count: > 0 } found && found.All(d => d.Groups[1].Value is "recvonly" or "inactive"));
    }

    /// <summary>
    /// The same offer from the same client, with credentials nobody has: go2rtc leaves the path the client uses and waits for one that never comes (ADR-004).
    /// </summary>
    /// <param name="offer">The offer go2rtc got.</param>
    /// <returns>The offer that ends the stream.</returns>
    public static string EndingOffer(string offer) =>
        Password().Replace(Credentials().Replace(offer, "a=ice-ufrag:" + Token(9)), "a=ice-pwd:" + Token(24));

    /// <summary>Whether the text is a list of codecs.</summary>
    /// <param name="codecs">What a client that wants MSE sent.</param>
    /// <returns>Whether it is.</returns>
    public static bool IsCodecs(string codecs) => Codecs().IsMatch(codecs);

    /// <summary>What a client is told about an error of go2rtc, whose own text can hold addresses of the site.</summary>
    /// <param name="text">What go2rtc said.</param>
    /// <returns>The code.</returns>
    public static string ErrorCode(string text) =>
        text.Contains("codecs not matched", StringComparison.Ordinal) ? VideoErrors.CodecUnsupported : VideoProviderErrors.SourceFailed;

    private static string Token(int bytes) => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(bytes)).Replace('-', '+').Replace('_', '/');

    [GeneratedRegex(@"^a=ice-ufrag:[^\r\n]+", RegexOptions.Multiline | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Credentials();

    [GeneratedRegex(@"^a=ice-pwd:[^\r\n]+", RegexOptions.Multiline | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Password();

    // Read in one strict way: letter=text up to CR LF or LF, no other control character anywhere. So the gateway reads the same lines as the node.
    [GeneratedRegex(@"\A([a-z]=[^\p{Cc}]*\r?\n)+\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Lines();

    [GeneratedRegex(@"^m=", RegexOptions.Multiline | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Media();

    [GeneratedRegex(@"^a=(sendrecv|sendonly|recvonly|inactive)\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Directions();

    [GeneratedRegex(@"^a=(candidate:[^\r\n]*|end-of-candidates)\r?\n", RegexOptions.Multiline | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Candidates();

    [GeneratedRegex(@"^[A-Za-z0-9., _\-]{1,1000}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Codecs();
}
