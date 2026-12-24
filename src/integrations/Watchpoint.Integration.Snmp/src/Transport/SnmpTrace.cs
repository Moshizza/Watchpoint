using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Sdk.Logging;

namespace Watchpoint.Integration.Snmp.Transport;

/// <summary>
/// The protocol trace of a connection (INT §10): requests, responses, traps and informs, with peer, request id, datagram size and
/// the beginning of the variable bindings. Never the datagram itself (it carries the community), and every secret of the
/// connection is masked in what a peer echoes. Nothing is formatted while the trace is off.
/// </summary>
internal sealed class SnmpTrace(ILogger logger)
{
    // Enough to fill an excerpt; a binding is taken whole, so that a secret in it is masked before the cut.
    private const int MaxText = 4 * RedactionExtensions.MaxExcerpt;

    private string[] _secrets = [];

    public bool Enabled => logger.IsEnabled(LogLevel.Trace);

    public void AddSecret(string secret)
    {
        if (secret.Length > 0)
        {
            _secrets = [.. _secrets.Append(secret).Distinct(StringComparer.Ordinal).OrderByDescending(s => s.Length)];
        }
    }

    public void Write(string direction, string what, int bytes, IEnumerable<SnmpVarbind>? varbinds = null)
    {
        if (!Enabled)
        {
            return;
        }

        var line = new StringBuilder(what).Append(CultureInfo.InvariantCulture, $", {bytes} bytes");
        if (varbinds is not null)
        {
            var text = new StringBuilder();
            foreach (var varbind in varbinds)
            {
                text.Append(text.Length == 0 ? ": " : ", ").Append(varbind.Oid);
                if (varbind.Value is { } value)
                {
                    text.Append('=').Append(value.Text);
                }

                if (text.Length > MaxText)
                {
                    break;
                }
            }

            var masked = Mask(text.ToString());
            line.Append(masked.Length > RedactionExtensions.MaxExcerpt ? masked[..RedactionExtensions.MaxExcerpt] + "…" : masked);
        }

        logger.LogProtocolTrace(true, direction, Mask(line.ToString()).ReplaceLineEndings(" "));
    }

    private string Mask(string text)
    {
        foreach (var secret in _secrets)
        {
            text = text.Replace(secret, "***", StringComparison.Ordinal);
        }

        return text;
    }
}
