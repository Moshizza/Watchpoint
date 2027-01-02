using System.Text.RegularExpressions;

namespace Watchpoint.PushRelay.Push;

internal enum PushPriority
{
    Critical,
    High,
    Normal,
}

/// <summary>What a message is, as far as the relay, Apple and Google may know.</summary>
internal enum PushKind
{
    /// <summary>An alarm was raised or escalated.</summary>
    Alarm,

    /// <summary>Something happened to an alarm that the person was told of.</summary>
    AlarmChanged,

    /// <summary>Anything else.</summary>
    Notice,

    /// <summary>The person asked for it.</summary>
    Test,
}

/// <summary>One message for one phone (spec PSH §3.6).</summary>
/// <param name="Id">Made by the node; the same when it sends the message again, so that the phone shows it once.</param>
/// <param name="RelayToken">The phone.</param>
/// <param name="Kind">Chooses the general text.</param>
/// <param name="Priority">How urgent it is.</param>
/// <param name="TtlSeconds">How long Apple or Google may keep it for a phone that is away.</param>
/// <param name="CollapseKey">A newer message with the same one takes the place of the older one. It says nothing by itself.</param>
/// <param name="Encrypted">What the message is about, for the phone only.</param>
internal sealed partial record PushMessage(Guid Id, string RelayToken, PushKind Kind, PushPriority Priority, int TtlSeconds, string? CollapseKey = null, string? Encrypted = null)
{
    /// <summary>The most messages in one call.</summary>
    public const int MostAtOnce = 500;

    /// <summary>
    /// The longest encrypted part, in characters. Apple and Google take 4,096 bytes for everything; the rest is for the text and the ids.
    /// </summary>
    public const int LongestEncrypted = 3072;

    private const int LongestTtl = 28 * 24 * 3600;

    public bool IsValid => RelayToken is { Length: > 0 and <= 100 } && TtlSeconds is >= 0 and <= LongestTtl
        && (CollapseKey is null || Key().IsMatch(CollapseKey)) && (Encrypted is null || Text().IsMatch(Encrypted));

    [GeneratedRegex(@"\A[0-9A-Za-z_\-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Key();

    [GeneratedRegex(@"\A[0-9A-Za-z_\-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Text();
}

internal sealed record PushRequest(IReadOnlyList<PushMessage> Messages);

internal enum PushResult
{
    /// <summary>Apple or Google took it. Whether the phone has it, nobody says.</summary>
    Sent,

    /// <summary>The site, or Apple or Google for this phone, had too many.</summary>
    Throttled,

    /// <summary>Not sent, or nobody knows: the node sends it again.</summary>
    Error,

    /// <summary>The phone is gone: the app was removed, or has a new token.</summary>
    InvalidToken,

    /// <summary>The relay does not have the token: the node registers the phone again and sends again.</summary>
    UnknownToken,

    /// <summary>The encrypted part is longer than <see cref="PushMessage.LongestEncrypted"/>.</summary>
    TooLong,
}

/// <param name="Result">What became of the message.</param>
/// <param name="Reason">A code for people who look for the cause, never a text of somebody else.</param>
internal sealed record PushAnswer(PushResult Result, string? Reason = null);

/// <summary>The answers, in the order of the messages.</summary>
internal sealed record PushAnswers(IReadOnlyList<PushAnswer> Results);

/// <summary>A message with everything that a provider needs.</summary>
internal sealed record Delivery(PushMessage Message, Guid SiteId, string DeviceToken, string App, string Text, DateTimeOffset RegisteredAt);

/// <summary>Apple or Google.</summary>
internal interface IPushProvider
{
    Tokens.PushPlatform Platform { get; }

    /// <summary>Hands a message over. It may throw when the other side does not answer.</summary>
    Task<PushAnswer> SendAsync(Delivery delivery, CancellationToken ct);
}
