using System.Text;

namespace Watchpoint.Integration.Mqtt;

/// <summary>Removes the connection's secrets from text that leaves the connector (a broker or a device may echo them).</summary>
internal sealed class SecretMask
{
    private const int MinKeyLineLength = 32;

    private readonly string[] _values;

    public SecretMask(params string?[] secrets)
    {
        var values = new List<string>();
        foreach (var secret in secrets)
        {
            if (string.IsNullOrEmpty(secret))
            {
                continue;
            }

            values.Add(secret);
            // A key can come back with other line ends or in part: its long lines are masked on their own.
            values.AddRange(secret.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Where(l => l.Length >= MinKeyLineLength && !l.StartsWith('-')));
        }

        _values = [.. values.OrderByDescending(v => v.Length)];
        MaxBytes = _values.Length == 0 ? 0 : _values.Max(Encoding.UTF8.GetByteCount);
    }

    /// <summary>Gets the size of the longest secret: text cut short is masked with this much more than what is shown.</summary>
    public int MaxBytes { get; }

    public string Apply(string text)
    {
        foreach (var value in _values)
        {
            text = text.Replace(value, "***", StringComparison.Ordinal);
        }

        return text;
    }
}
