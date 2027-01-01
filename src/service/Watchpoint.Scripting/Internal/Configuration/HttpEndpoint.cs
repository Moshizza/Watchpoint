using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Security;
using Watchpoint.Kernel.Validation;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Storage;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Scripting.Internal.Configuration;

/// <summary>An address of another system that scripts may send requests to: the object <c>scripts.httpEndpoint</c> (spec SCR §9).</summary>
/// <param name="Id">The id.</param>
/// <param name="Key">The key.</param>
/// <param name="BaseUrl">What every address begins with.</param>
/// <param name="Methods">The methods allowed.</param>
/// <param name="Headers">The headers the node sets.</param>
/// <param name="SecretHeaders">The headers whose values are in the vault.</param>
/// <param name="CaPem">The own certificate authority, when the server is checked against one.</param>
/// <param name="Pin">The public key of the server, when that is what it is known by.</param>
internal sealed record HttpEndpoint(Guid Id, string Key, Uri BaseUrl, IReadOnlySet<string> Methods, IReadOnlyDictionary<string, string> Headers,
    IReadOnlyDictionary<string, SecretId> SecretHeaders, string? CaPem, string? Pin)
{
    /// <summary>The object type.</summary>
    public const string Type = "scripts.httpEndpoint";

    /// <summary>The shortest secret: a shorter one could not be told from ordinary text in an answer.</summary>
    public const int MinSecretLength = 8;

    /// <summary>What belongs to the connection, which the node makes, and how an answer is packed, which it must be able to read.</summary>
    private static readonly HashSet<string> _ofTheConnection = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Length", "Transfer-Encoding", "Connection", "Keep-Alive", "Upgrade", "TE", "Trailer", "Expect", "HTTP2-Settings", "Accept-Encoding",
    };

    /// <summary>What tells a server to take another method than that of the request.</summary>
    private static readonly HashSet<string> _otherMethod = new(StringComparer.OrdinalIgnoreCase) { "X-HTTP-Method-Override", "X-HTTP-Method", "X-Method-Override" };

    private static readonly string[] _material = ["baseUrl", "methods", "headers", "secretHeaders", "tls"];

    private static readonly string[] _credentials = ["auth", "cookie", "key", "token", "secret", "password", "credential", "signature", "session"];

    /// <summary>Gets who the secrets of an entry belong to.</summary>
    public static SecretOwner OwnerOf(Guid endpoint) => new(ScriptingDbContext.ModuleName, endpoint);

    /// <summary>Reads a published entry. The document was checked when it was published.</summary>
    public static HttpEndpoint Read(EndpointRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        using var document = JsonDocument.Parse(record.Document);
        var content = document.RootElement;
        var tls = content.TryGetProperty("tls", out var given) ? given : default;
        var mode = ScriptReader.Text(tls, "mode");
        return new HttpEndpoint(record.Id, record.Key, new Uri(ScriptReader.Text(content, "baseUrl")!), content.GetProperty("methods").EnumerateArray().Select(m => m.GetString()!).ToHashSet(StringComparer.Ordinal),
            Members(content, "headers").ToDictionary(h => h.Name, h => h.Value.GetString()!, StringComparer.OrdinalIgnoreCase),
            Members(content, "secretHeaders").ToDictionary(h => h.Name, h => SecretOf(h.Value) ?? default, StringComparer.OrdinalIgnoreCase),
            mode == "ca" ? ScriptReader.Text(tls, "caPem") : null, mode == "pin" ? ScriptReader.Text(tls, "pinSha256") : null);
    }

    /// <summary>What the schema cannot say about an entry, besides its key and its secrets.</summary>
    public static IEnumerable<Problem> Check(JsonElement content)
    {
        if (ScriptReader.Text(content, "baseUrl") is { } address && !IsAddress(address))
        {
            yield return ScriptReader.Error(ScriptErrors.EndpointAddress, "/baseUrl");
        }

        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (var header in Members(content, "headers"))
        {
            var path = JsonPointer.Append("/headers", header.Name);
            if (!IsHeader(header.Name) || header.Value.GetString() is not { } value || !IsHeaderValue(value) || !names.Add(header.Name))
            {
                yield return ScriptReader.Error(ScriptErrors.EndpointHeader, path, ("header", header.Name));
            }
            else if (_credentials.Any(c => header.Name.Contains(c, StringComparison.OrdinalIgnoreCase)))
            {
                yield return ScriptReader.Error(ScriptErrors.EndpointHeaderSecret, path, ("header", header.Name));
            }
        }

        foreach (var header in Members(content, "secretHeaders").Where(h => !IsHeader(h.Name) || !names.Add(h.Name)))
        {
            yield return ScriptReader.Error(ScriptErrors.EndpointHeader, JsonPointer.Append("/secretHeaders", header.Name), ("header", header.Name));
        }

        if (content.TryGetProperty("tls", out var tls) && !IsTls(tls))
        {
            yield return ScriptReader.Error(ScriptErrors.EndpointTls, "/tls");
        }
    }

    /// <summary>The secret a header refers to, by its path.</summary>
    public static IEnumerable<(string Header, string Path, SecretId? Secret)> Secrets(JsonElement content) =>
        Members(content, "secretHeaders").Select(h => (h.Name, JsonPointer.Append("/secretHeaders", h.Name), SecretOf(h.Value)));

    /// <summary>
    /// The secrets that an entry may go on using: those it has, as long as it leads to the same place. A secret never follows to another address, or to
    /// a server that is known by something else.
    /// </summary>
    public static IReadOnlySet<SecretId> Keeps(EndpointRecord? live, JsonElement content)
    {
        if (live is null)
        {
            return new HashSet<SecretId>();
        }

        using var document = JsonDocument.Parse(live.Document);
        var before = document.RootElement;
        return Same(before, content, "baseUrl") && Same(before, content, "tls") ? Secrets(before).Select(s => s.Secret).OfType<SecretId>().ToHashSet() : new HashSet<SecretId>();
    }

    /// <summary>Whether a change decides where requests and secrets go, and not only what the entry is called.</summary>
    public static bool IsMaterial(EndpointRecord? live, JsonElement content)
    {
        if (live is null)
        {
            return true;
        }

        using var document = JsonDocument.Parse(live.Document);
        return _material.Any(p => !Same(document.RootElement, content, p));
    }

    /// <summary>Whether a header can be sent and is not one of the connection.</summary>
    public static bool IsHeader(string name) =>
        name.Length is > 0 and <= 100 && name.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c, StringComparison.Ordinal))
        && !_ofTheConnection.Contains(name) && !name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a script may set a header that its entry does not set: the methods of the entry hold for the other system too.</summary>
    public bool MaySet(string name) => IsHeader(name) && !_otherMethod.Contains(name) && !Headers.ContainsKey(name) && !SecretHeaders.ContainsKey(name);

    /// <summary>Whether the value of a header can be sent: visible ASCII and spaces, no line break.</summary>
    public static bool IsHeaderValue(string value) => value.All(c => c is >= ' ' and <= '~' or '\t');

    /// <summary>Whether a value can be the secret of a header.</summary>
    public static bool IsSecretValue(string value) => value.Trim().Length >= MinSecretLength && IsHeaderValue(value);

    private static bool IsAddress(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Length > 0 && uri.UserInfo.Length == 0
        && !text.Contains('?', StringComparison.Ordinal) && !text.Contains('#', StringComparison.Ordinal) && !text.Contains('\\', StringComparison.Ordinal);

    private static bool IsTls(JsonElement tls)
    {
        switch (ScriptReader.Text(tls, "mode"))
        {
            case "pin":
                return ServerCertificate.ParsePin(ScriptReader.Text(tls, "pinSha256")) is not null;
            case "ca":
                try
                {
                    var roots = new X509Certificate2Collection();
                    roots.ImportFromPem(ScriptReader.Text(tls, "caPem") ?? string.Empty);
                    var any = roots.Count > 0;
                    foreach (var root in roots)
                    {
                        root.Dispose();
                    }

                    return any;
                }
                catch (CryptographicException)
                {
                    return false;
                }

            default:
                return true;
        }
    }

    private static bool Same(JsonElement before, JsonElement after, string name)
    {
        var had = before.TryGetProperty(name, out var old);
        return had == after.TryGetProperty(name, out var now) && (!had || JsonElement.DeepEquals(old, now));
    }

    private static SecretId? SecretOf(JsonElement value) => SecretId.TryParse(ScriptReader.Text(value, "$secretRef"), out var id) ? id : null;

    private static IEnumerable<JsonProperty> Members(JsonElement content, string name) =>
        content.TryGetProperty(name, out var found) && found.ValueKind == JsonValueKind.Object ? found.EnumerateObject() : Enumerable.Empty<JsonProperty>();
}
