using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Watchpoint.Health.Internal.Bundle;

/// <summary>
/// The redaction pass of a diagnostic bundle (spec HLT §8 step 3, HLT-U-025): values of properties named like secrets
/// (the HST policy), URL credentials (<c>rtsp://user:pass@</c>), <c>Authorization:</c> headers, e-mail addresses and phone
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

    /// <summary>Redacts one line (or any text without line structure).</summary>
    /// <param name="text">The text.</param>
    /// <returns>The redacted text.</returns>
    public string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var result = JsonSecret().Replace(text, m => $"{m.Groups["name"].Value}\"{Mask}\"");
        result = KeyValueSecret().Replace(result, m => $"{m.Groups["name"].Value}{Mask}");
        result = AuthorizationHeader().Replace(result, m => $"{m.Groups["name"].Value}{Mask}");
        result = UrlCredentials().Replace(result, m => $"{m.Groups["scheme"].Value}{Mask}@");
        result = Email().Replace(result, m => Hash("email", m.Value));
        result = InternationalPhone().Replace(result, m => Hash("phone", m.Value));
        result = NationalPhone().Replace(result, m => Hash("phone", m.Value));
        if (redactIps)
        {
            result = IPv4().Replace(result, m => Hash("ip", m.Value));
        }

        return result;
    }

    private string Hash(string kind, string value)
    {
        var digest = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value.ToLowerInvariant()));
        return $"{kind}:{Convert.ToHexStringLower(digest.AsSpan(0, 6))}";
    }

    // "password": "x" / "apiKey":"x" (JSON, including Serilog CLEF properties).
    [GeneratedRegex(@"(?<name>""[^""]*(?:password|secret|token|apikey|authorization|cookie)[^""]*""\s*:\s*)""(?:[^""\\]|\\.)*""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JsonSecret();

    // password=x / token: x (message templates, query strings).
    [GeneratedRegex(@"(?<name>\b\w*(?:password|secret|token|apikey|cookie)\w*\s*[=:]\s*)(?!"")[^\s&;,""]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KeyValueSecret();

    // Authorization: Bearer abc / Basic abc.
    [GeneratedRegex(@"(?<name>\bAuthorization\s*:\s*)(?:\w+\s+)?[^\s""]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AuthorizationHeader();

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

/// <summary>A writer that redacts each line before passing it on.</summary>
internal sealed class RedactingWriter(TextWriter inner, Redactor redactor) : TextWriter
{
    private readonly StringBuilder _line = new();

    public override Encoding Encoding => inner.Encoding;

    public override void Write(char value)
    {
        if (value == '\n')
        {
            inner.Write(redactor.Redact(_line.ToString()));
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

    public override void Flush()
    {
        if (_line.Length > 0)
        {
            inner.Write(redactor.Redact(_line.ToString()));
            _line.Clear();
        }

        inner.Flush();
    }

    public override async Task FlushAsync()
    {
        Flush();
        await inner.FlushAsync().ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Flush();
        }

        base.Dispose(disposing);
    }
}
