using System.Buffers;
using System.Globalization;
using System.Net;
using System.Security;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Sdk.Logging;
using Watchpoint.Integration.Sdk.Net;
using Watchpoint.Integration.Sdk.Polling;

namespace Watchpoint.Integrations.Loading;

/// <summary>
/// Secret values a connection read, masked in its logs (with the declared secret field names): as they are, and as a protocol
/// message carries them (JSON, URL and XML escaped, Base64 — also inside a longer Base64 text such as <c>user:password</c> — and hexadecimal).
/// </summary>
public sealed partial class SecretRedaction(IReadOnlyCollection<string> fieldNames)
{
    private const string Masked = "***";
    private const int MinLength = 4;

    private static readonly SearchValues<char> _fieldEnds = SearchValues.Create(" \t\r\n&;");

    private readonly Lock _lock = new();
    private readonly HashSet<string> _known = new(StringComparer.Ordinal);

    // Longest first: a secret that starts with another one must not leave its end. Replaced as a whole, read without the lock.
    private string[] _values = [];
    private string[] _shortValues = [];

    /// <summary>Gets the declared secret field names.</summary>
    public IReadOnlyCollection<string> FieldNames { get; } = fieldNames;

    /// <summary>Masks <paramref name="value"/> from now on.</summary>
    /// <param name="value">A secret value.</param>
    public void Remember(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length == 0)
        {
            return;
        }

        lock (_lock)
        {
            if (!_known.Add(value))
            {
                return;
            }

            // Values of 1–3 characters would mask ordinary text in the logs; only a protocol trace masks them (MaskShort).
            if (value.Length < MinLength)
            {
                _shortValues = [.. _shortValues, value];
                return;
            }

            _values = [.. _values.Concat(Forms(value).Where(f => f.Length >= MinLength).SelectMany(WithRest)).Distinct(StringComparer.Ordinal).OrderByDescending(f => f.Length)];
        }
    }

    /// <summary>Masks the secret values, the declared secret fields and the credentials of HTTP headers in <paramref name="text"/>.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The masked text.</returns>
    public string Mask(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        // Values first: masking a field ends at a blank or a separator, and would leave the rest of a value that holds one.
        var masked = text;
        foreach (var value in Volatile.Read(ref _values))
        {
            masked = masked.Replace(value, Masked, StringComparison.Ordinal);
        }

        return CredentialHeader().Replace(RedactionExtensions.MaskSecrets(masked, FieldNames), "$1" + Masked);
    }

    /// <summary>Masks the secret values of 1–3 characters where they stand alone (not inside a word or a number).</summary>
    /// <param name="text">The text.</param>
    /// <returns>The masked text.</returns>
    public string MaskShort(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Volatile.Read(ref _shortValues).Aggregate(text, static (masked, value) =>
            Regex.Replace(masked, @"(?<![\p{L}\p{N}])" + Regex.Escape(value) + @"(?![\p{L}\p{N}])", Masked, RegexOptions.CultureInvariant));
    }

    [GeneratedRegex(@"\b((?:proxy-)?authorization\s*:\s*|(?:set-)?cookie\s*:\s*|x-api-key\s*:\s*)[^\r\n]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CredentialHeader();

    /// <summary>
    /// A form, and what masking <c>field=value</c> in the SDK, which ends at a blank or a separator, leaves of it. The rest is
    /// looked for only right after a mask: alone it can be ordinary text.
    /// </summary>
    private static IEnumerable<string> WithRest(string form) =>
        form.AsSpan().IndexOfAny(_fieldEnds) is > 0 and var cut ? [form, Masked + form[cut..]] : [form];

    private static IEnumerable<string> Forms(string value)
    {
        yield return value;
        yield return JsonEncodedText.Encode(value).ToString();
        yield return JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString();
        foreach (var url in new[] { Uri.EscapeDataString(value), WebUtility.UrlEncode(value) })
        {
            yield return url;
            yield return EscapedByte().Replace(url, static m => m.Value.ToLowerInvariant());
        }

        yield return WebUtility.HtmlEncode(value);
        yield return SecurityElement.Escape(value);

        var bytes = Encoding.UTF8.GetBytes(value);
        foreach (var separator in new[] { string.Empty, "-", " ", ":" })
        {
            var hex = string.Join(separator, bytes.Select(static b => b.ToString("X2", CultureInfo.InvariantCulture)));
            yield return hex;
            yield return hex.ToLowerInvariant();
        }

        // Base64 groups 3 bytes: the value reads in three ways, depending on where it starts in the encoded text. Only the
        // characters that depend on nothing but the value are compared.
        for (var offset = 0; offset < 3; offset++)
        {
            var encoded = Convert.ToBase64String([.. new byte[offset], .. bytes]);
            var from = ((offset * 8) + 5) / 6;
            var core = encoded[from..((offset + bytes.Length) * 8 / 6)];
            yield return core;
            yield return core.Replace('+', '-').Replace('/', '_');
        }
    }

    [GeneratedRegex("%[0-9A-F]{2}", RegexOptions.CultureInvariant)]
    private static partial Regex EscapedByte();
}

/// <summary>Polling loops of a connector (SDK <see cref="PollingLoop"/>), paused while the connection is not connected unless <c>RunWhenDisconnected</c>.</summary>
public sealed class ConnectorScheduler(IObservationSink sink, TimeProvider time) : IConnectorScheduler, IDisposable
{
    private readonly Lock _lock = new();
    private readonly List<(PollingLoop Loop, bool RunWhenDisconnected)> _loops = [];
    private bool _connected;
    private bool _disposed;

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _loops.Count;
            }
        }
    }

    public IDisposable SchedulePolling(string name, TimeSpan interval, Func<CancellationToken, ValueTask> work, PollingOptions? options = null)
    {
        options ??= new PollingOptions();
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var loop = new PollingLoop(name, interval, work, sink, time, options);
            if (!_connected && !options.RunWhenDisconnected)
            {
                loop.Pause();
            }

            var entry = (loop, options.RunWhenDisconnected);
            _loops.Add(entry);
            return new Registration(() =>
            {
                lock (_lock)
                {
                    _loops.Remove(entry);
                }

                loop.Dispose();
            });
        }
    }

    public bool IsPaused(string name)
    {
        lock (_lock)
        {
            return _loops.First(l => l.Loop.Name == name).Loop.IsPaused;
        }
    }

    /// <summary>Pauses or resumes the loops that do not run while disconnected.</summary>
    public void SetConnected(bool connected)
    {
        lock (_lock)
        {
            _connected = connected;
            foreach (var (loop, _) in _loops.Where(l => !l.RunWhenDisconnected))
            {
                if (connected)
                {
                    loop.Resume();
                }
                else
                {
                    loop.Pause();
                }
            }
        }
    }

    public void Dispose()
    {
        List<PollingLoop> loops;
        lock (_lock)
        {
            _disposed = true;
            loops = [.. _loops.Select(l => l.Loop)];
            _loops.Clear();
        }

        loops.ForEach(l => l.Dispose());
    }

    private sealed class Registration(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;

        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}

/// <summary>HTTP clients for the connector: the SDK's TLS policies (pin, custom CA, system trust); plain HTTP only when the settings field <c>allowInsecureHttp</c> is true.</summary>
public sealed class ConnectorHttp(bool allowInsecureHttp) : ISecureHttp
{
    public bool AllowInsecureHttp { get; } = allowInsecureHttp;

    public HttpClient CreateClient(HttpClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return SecureHttp.Instance.CreateClient(options with { AllowHttp = options.AllowHttp && AllowInsecureHttp });
    }
}
