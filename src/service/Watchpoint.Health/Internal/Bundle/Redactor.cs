using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Watchpoint.Health.Internal.Bundle;

/// <summary>
/// The redaction pass of a diagnostic bundle (spec HLT §8 step 3, HLT-U-025): values of properties named like secrets
/// (<see cref="SecretNames"/>), private key blocks, bearer tokens, URL credentials (<c>rtsp://user:pass@</c>), <c>Authorization:</c> headers, e-mail addresses and phone
/// numbers; IP addresses only when asked. Personal values are replaced by keyed hashes, stable within one bundle (so the
/// same address can be followed through the logs) and not reversible by dictionary across bundles.
/// </summary>
internal sealed partial class Redactor(bool redactIps, byte[] key)
{
    /// <summary>The mask of secret values.</summary>
    public const string Mask = "***";

    /// <summary>Creates a redactor with a fresh random key.</summary>
    /// <param name="redactIps">Whether IP addresses are hashed too.</param>
    /// <returns>The redactor.</returns>
    public static Redactor Create(bool redactIps) => new(redactIps, RandomNumberGenerator.GetBytes(32));

    /// <summary>Redacts a text: secrets masked, personal values hashed (a whole text: a private key block may span lines).</summary>
    /// <param name="text">The text.</param>
    /// <returns>The redacted text.</returns>
    public string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Personal(MaskSecrets(text));
    }

    /// <summary>Redacts one line of a stream, following private key blocks across lines.</summary>
    /// <param name="line">The line, without its end.</param>
    /// <param name="inPrivateKey">Whether the previous lines opened a private key block that is not closed yet; updated.</param>
    /// <returns>The redacted line.</returns>
    public string RedactLine(string line, ref bool inPrivateKey)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (inPrivateKey)
        {
            var end = PrivateKeyEnd().Match(line);
            if (!end.Success)
            {
                return Mask;
            }

            inPrivateKey = false;
            line = Mask + line[end.Index..];
        }

        var opened = PrivateKeyBegin().Match(line);
        if (opened.Success && !PrivateKeyEnd().IsMatch(line, opened.Index))
        {
            inPrivateKey = true;
            line = line[..(opened.Index + opened.Length)] + Mask;
        }

        return Redact(line);
    }

    /// <summary>
    /// Masks the secrets of a text, without touching personal values: private key blocks, values of names in
    /// <see cref="SecretNames"/> (JSON members, quoted or not, and <c>name=value</c> / <c>name: value</c> pairs, so connection
    /// strings too), <c>Authorization</c> headers, bearer tokens and URL credentials.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns>The text with its secrets masked.</returns>
    public static string MaskSecrets(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var result = PrivateKeyBlock().Replace(text, m => $"{m.Groups["begin"].Value}{Mask}{m.Groups["end"].Value}");
        result = MaskValues(result, JsonMember(), quoted: true);
        result = AuthorizationHeader().Replace(result, m => $"{m.Groups["name"].Value}{Mask}");
        result = BearerToken().Replace(result, m => $"{m.Groups["name"].Value}{Mask}");
        result = MaskValues(result, KeyValue(), quoted: false);
        return UrlCredentials().Replace(result, m => $"{m.Groups["scheme"].Value}{Mask}@");
    }

    private string Personal(string text)
    {
        var result = Email().Replace(text, m => Hash("email", m.Value));
        result = InternationalPhone().Replace(result, m => Hash("phone", m.Value));
        result = NationalPhone().Replace(result, m => Hash("phone", m.Value));
        return redactIps ? IPv4().Replace(result, m => Hash("ip", m.Value)) : result;
    }

    /// <summary>
    /// Replaces the <c>value</c> group of the pattern's matches whose <c>name</c> is a secret. The pattern consumes only the
    /// name and its separator (the value is a look-ahead), so a pair inside the value of another pair is still found.
    /// </summary>
    private static string MaskValues(string text, Regex pattern, bool quoted)
    {
        System.Text.StringBuilder? masked = null;
        var position = 0;
        foreach (Match match in pattern.Matches(text))
        {
            var value = match.Groups["value"];
            if (match.Index < position || !value.Success || !SecretNames.IsSecret(match.Groups["name"].Value))
            {
                continue;
            }

            masked ??= new System.Text.StringBuilder(text.Length);
            masked.Append(text, position, value.Index - position).Append(quoted ? $"\"{Mask}\"" : Mask);
            position = value.Index + value.Length;
        }

        return masked is null ? text : masked.Append(text, position, text.Length - position).ToString();
    }

    private string Hash(string kind, string value)
    {
        var digest = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value.ToLowerInvariant()));
        return $"{kind}:{Convert.ToHexStringLower(digest.AsSpan(0, 6))}";
    }

    // "password": "x", "pin": 1234, "enabled": true (JSON, including Serilog CLEF properties); objects and arrays are walked into.
    [GeneratedRegex(@"""(?<name>[^""\\]{1,128})""\s*:\s*(?=(?<value>""(?:[^""\\]|\\.)*""|-?\d[\d.eE+-]*|true|false))", RegexOptions.CultureInvariant)]
    private static partial Regex JsonMember();

    // password=x, Password=x; in a connection string, token: x, api-key = 'x', secret="x y" (message templates, query strings).
    [GeneratedRegex(@"(?<![\w.-])(?<name>[A-Za-z_][\w.-]{0,80})\s*[=:]\s*(?=(?<value>""(?:[^""\\]|\\.)*""|[^\s&;,""]+))", RegexOptions.CultureInvariant)]
    private static partial Regex KeyValue();

    // Authorization: Bearer abc / Basic abc (a known scheme, so the next word of the line is not taken for one).
    [GeneratedRegex(@"(?<name>\bAuthorization\s*:\s*)(?:(?:Bearer|Basic|Digest|Negotiate|NTLM|Token|ApiKey|SharedKey|AWS4-HMAC-SHA256)\s+)?[^\s""]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AuthorizationHeader();

    // Bearer eyJ... anywhere (a header logged without its name).
    [GeneratedRegex(@"(?<name>\bBearer\s+)(?!\*\*\*)[A-Za-z0-9._~+/-][A-Za-z0-9._~+/=-]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BearerToken();

    // -----BEGIN (RSA |EC |ENCRYPTED |OPENSSH )PRIVATE KEY----- ... -----END ... PRIVATE KEY----- (or the end of the text).
    [GeneratedRegex(@"(?<begin>-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----).*?(?<end>-----END [A-Z0-9 ]*PRIVATE KEY-----|\z)", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex PrivateKeyBlock();

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----", RegexOptions.CultureInvariant)]
    private static partial Regex PrivateKeyBegin();

    [GeneratedRegex(@"-----END [A-Z0-9 ]*PRIVATE KEY-----", RegexOptions.CultureInvariant)]
    private static partial Regex PrivateKeyEnd();

    // rtsp://user:pass@host, https://user:pass@host.
    [GeneratedRegex(@"(?<scheme>\b[a-z][a-z0-9+.-]*://)[^/\s:@""]+:[^/\s@""]*@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlCredentials();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex Email();

    // +33 6 12 34 56 78, +1 (555) 010-9999: a leading + and 8 to 15 digits.
    [GeneratedRegex(@"(?<![\w+])\+\d[\d ().-]{6,18}\d(?!\w)", RegexOptions.CultureInvariant)]
    private static partial Regex InternationalPhone();

    // 06 12 34 56 78, 0612345678, 06.12.34.56.78 (not dates, not versions).
    [GeneratedRegex(@"(?<![\w.:-])0\d(?:[ .-]?\d{2}){4}(?![\w.:-])", RegexOptions.CultureInvariant)]
    private static partial Regex NationalPhone();

    [GeneratedRegex(@"(?<![\w.])(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)(?![\w.])", RegexOptions.CultureInvariant)]
    private static partial Regex IPv4();
}

/// <summary>
/// A writer that redacts each line before passing it on. Only complete lines are written, even on <see cref="Flush"/>, so a
/// secret split by a flush is never seen in two halves; the unfinished last line is written on dispose.
/// </summary>
internal sealed class RedactingWriter(TextWriter inner, Redactor redactor) : TextWriter
{
    private readonly StringBuilder _line = new();
    private bool _inPrivateKey;
    private bool _disposed;

    public override Encoding Encoding => inner.Encoding;

    public override void Write(char value)
    {
        if (value == '\n')
        {
            inner.Write(redactor.RedactLine(_line.ToString(), ref _inPrivateKey));
            inner.Write('\n');
            _line.Clear();
            return;
        }

        _line.Append(value);
    }

    public override void Write(string? value)
    {
        foreach (var c in value ?? string.Empty)
        {
            Write(c);
        }
    }

    /// <summary>Flushes the complete lines written so far; an unfinished line stays buffered until it ends or the writer is disposed.</summary>
    public override void Flush() => inner.Flush();

    public override Task FlushAsync() => inner.FlushAsync();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            if (_line.Length > 0)
            {
                inner.Write(redactor.RedactLine(_line.ToString(), ref _inPrivateKey));
                _line.Clear();
            }

            inner.Flush();
        }

        base.Dispose(disposing);
    }
}
