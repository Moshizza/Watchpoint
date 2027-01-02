using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Watchpoint.Automations.Contracts;

/// <summary>What the header of a webhook says, for automations (spec AUT §6) and for scripts (SCR §8): <c>t=&lt;unix seconds&gt;[,id=&lt;id&gt;],v1=&lt;hex&gt;</c>.</summary>
/// <param name="Time">When the sender signed it, as written.</param>
/// <param name="At">The same.</param>
/// <param name="Id">What the sender calls the event, if it does.</param>
/// <param name="Mac">The signature.</param>
/// <remarks>
/// The form is that of the webhooks this service sends (NOT §5): HMAC-SHA256 over <c>t.body</c>, with an id over <c>t.id.body</c>. An id has no point and a body is a JSON
/// object, so neither can be taken for the other.
/// </remarks>
public sealed partial record HookSignature(string Time, DateTimeOffset At, string? Id, ReadOnlyMemory<byte> Mac)
{
    /// <summary>The header.</summary>
    public const string Header = "X-Watchpoint-Signature";

    /// <summary>How far the clock of a sender may be off, and how long a request can be used.</summary>
    public static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    /// <summary>Whether it is of now: neither too old nor too far ahead.</summary>
    /// <param name="now">The time.</param>
    /// <returns>Whether it is.</returns>
    public bool IsFresh(DateTimeOffset now) => (now - At).Duration() <= Tolerance;

    /// <summary>Reads a header.</summary>
    /// <param name="header">The header.</param>
    /// <returns>What it says; <see langword="null"/> when it is not of this form.</returns>
    public static HookSignature? Parse(string? header)
    {
        string? t = null, id = null, v1 = null;
        foreach (var part in (header is { Length: <= 300 } ? header : string.Empty).Split(',', StringSplitOptions.TrimEntries))
        {
            // Each part once: which of two would count is nobody's to guess.
            var at = part.IndexOf('=', StringComparison.Ordinal);
            switch (at > 0 ? part[..at] : null)
            {
                case "t" when t is null:
                    t = part[(at + 1)..];
                    break;
                case "id" when id is null:
                    id = part[(at + 1)..];
                    break;
                case "v1" when v1 is null:
                    v1 = part[(at + 1)..];
                    break;
                default:
                    return null;
            }
        }

        return t is { Length: <= 11 } && long.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && (id is null || IdPattern().IsMatch(id))
            && v1 is not null && MacPattern().IsMatch(v1)
            ? new HookSignature(t, DateTimeOffset.FromUnixTimeSeconds(seconds), id, Convert.FromHexString(v1)) : null;
    }

    /// <summary>Whether a body was signed with a secret. It takes as long for a wrong signature as for a right one.</summary>
    /// <param name="secret">The secret.</param>
    /// <param name="body">The body.</param>
    /// <returns>Whether it was.</returns>
    public bool Matches(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> body) => CryptographicOperations.FixedTimeEquals(Mac.Span, Sign(secret, Time, Id, body));

    /// <summary>Signs a body.</summary>
    /// <param name="secret">The secret.</param>
    /// <param name="time">The time, as written.</param>
    /// <param name="id">The id, if there is one.</param>
    /// <param name="body">The body.</param>
    /// <returns>The signature.</returns>
    public static byte[] Sign(ReadOnlySpan<byte> secret, string time, string? id, ReadOnlySpan<byte> body)
    {
        using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, secret);
        mac.AppendData(Encoding.ASCII.GetBytes(id is null ? time + "." : $"{time}.{id}."));
        mac.AppendData(body);
        return mac.GetHashAndReset();
    }

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex MacPattern();
}
