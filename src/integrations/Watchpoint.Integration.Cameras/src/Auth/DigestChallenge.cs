using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace Watchpoint.Integration.Cameras.Auth;

/// <summary>
/// The challenge of a camera for digest authentication, over HTTP and RTSP (RFC 7616, RFC 2617): MD5 and SHA-256, with
/// <c>qop=auth</c> or without qop. SHA-256 is taken when the camera offers both.
/// </summary>
internal sealed class DigestChallenge
{
    private readonly bool _sha256;
    private readonly bool _session;
    private readonly bool _qop;
    private readonly string _realm;
    private readonly string _nonce;
    private readonly string? _opaque;
    private readonly string? _algorithm;
    private int _count;

    private DigestChallenge(Dictionary<string, string> parts, bool sha256, bool session, bool qop)
    {
        (_sha256, _session, _qop) = (sha256, session, qop);
        _realm = parts.GetValueOrDefault("realm", string.Empty);
        _nonce = parts["nonce"];
        _opaque = parts.GetValueOrDefault("opaque");
        _algorithm = parts.GetValueOrDefault("algorithm");
    }

    /// <summary>The best challenge of those a camera sent, or <see langword="null"/> when it offers no digest that is known here.</summary>
    public static DigestChallenge? Choose(IEnumerable<AuthenticationHeaderValue> offered)
    {
        DigestChallenge? best = null;
        foreach (var offer in offered.Where(o => o.Scheme.Equals("Digest", StringComparison.OrdinalIgnoreCase)).Take(8))
        {
            var parts = Parse(offer.Parameter ?? string.Empty);
            var name = parts.GetValueOrDefault("algorithm", "MD5");
            var session = name.EndsWith("-sess", StringComparison.OrdinalIgnoreCase);
            name = session ? name[..^5] : name;
            var sha256 = name.Equals("SHA-256", StringComparison.OrdinalIgnoreCase);
            var qops = parts.GetValueOrDefault("qop", string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var qop = qops.Contains("auth", StringComparer.OrdinalIgnoreCase);
            if (!parts.TryGetValue("nonce", out var nonce) || nonce.Length == 0 || (!sha256 && !name.Equals("MD5", StringComparison.OrdinalIgnoreCase))
                || (qops.Length > 0 && !qop))
            {
                continue;
            }

            if (best is null || (sha256 && !best._sha256))
            {
                best = new DigestChallenge(parts, sha256, session, qop);
            }
        }

        return best;
    }

    /// <summary>The value of the <c>Authorization</c> header after the word <c>Digest</c>.</summary>
    /// <param name="credentials">The user and the password.</param>
    /// <param name="method">The method of the request.</param>
    /// <param name="uri">The address as the request line has it.</param>
    /// <param name="clientNonce">A nonce of the client; random when it is not given.</param>
    public string Answer(CameraCredentials credentials, string method, string uri, string? clientNonce = null)
    {
        var cnonce = clientNonce ?? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var count = Interlocked.Increment(ref _count).ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
        var secret = Hash($"{credentials.User}:{_realm}:{credentials.Password}");
        if (_session)
        {
            secret = Hash($"{secret}:{_nonce}:{cnonce}");
        }

        var request = Hash($"{method}:{uri}");
        var response = Hash(_qop ? $"{secret}:{_nonce}:{count}:{cnonce}:auth:{request}" : $"{secret}:{_nonce}:{request}");

        var text = new StringBuilder();
        if (credentials.User.All(char.IsAscii))
        {
            text.Append("username=").Append(Quoted(credentials.User));
        }
        else
        {
            text.Append("username*=UTF-8''").Append(Uri.EscapeDataString(credentials.User));
        }

        text.Append(", realm=").Append(Quoted(_realm)).Append(", nonce=").Append(Quoted(_nonce)).Append(", uri=").Append(Quoted(uri))
            .Append(", response=\"").Append(response).Append('"');
        if (_algorithm is not null)
        {
            text.Append(", algorithm=").Append(_sha256 ? "SHA-256" : "MD5").Append(_session ? "-sess" : string.Empty);
        }

        if (_opaque is not null)
        {
            text.Append(", opaque=").Append(Quoted(_opaque));
        }

        if (_qop)
        {
            text.Append(", qop=auth, nc=").Append(count);
        }

        if (_qop || _session)
        {
            text.Append(", cnonce=").Append(Quoted(cnonce));
        }

        return text.ToString();
    }

    private static string Quoted(string value) => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    [SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms", Justification = "RFC 2617: most cameras know digest with MD5 only.")]
    private string Hash(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return Convert.ToHexStringLower(_sha256 ? SHA256.HashData(bytes) : MD5.HashData(bytes));
    }

    /// <summary>Reads <c>name=value</c> and <c>name="value"</c>, separated by commas; what is written wrong is left out.</summary>
    private static Dictionary<string, string> Parse(string text)
    {
        var parts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var at = 0;
        while (at < text.Length)
        {
            var equals = text.IndexOf('=', at);
            if (equals < 0)
            {
                break;
            }

            var name = text[at..equals].Trim(' ', '\t', ',');
            at = equals + 1;
            while (at < text.Length && text[at] is ' ' or '\t')
            {
                at++;
            }

            var value = new StringBuilder();
            if (at < text.Length && text[at] == '"')
            {
                for (at++; at < text.Length && text[at] != '"'; at++)
                {
                    if (text[at] == '\\' && at + 1 < text.Length)
                    {
                        at++;
                    }

                    value.Append(text[at]);
                }

                var comma = text.IndexOf(',', Math.Min(at, text.Length));
                at = comma < 0 ? text.Length : comma + 1;
            }
            else
            {
                var comma = text.IndexOf(',', at);
                var end = comma < 0 ? text.Length : comma;
                value.Append(text[at..end].Trim());
                at = end + 1;
            }

            // Written back into a header: nothing that a header cannot hold.
            if (name.Length > 0 && !value.ToString().Any(char.IsControl))
            {
                parts.TryAdd(name, value.ToString());
            }
        }

        return parts;
    }
}
