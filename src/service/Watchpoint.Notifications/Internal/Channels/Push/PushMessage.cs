using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;

namespace Watchpoint.Notifications.Internal.Channels.Push;

/// <summary>
/// What goes to one phone (spec PSH §4.4): everything a person reads is encrypted with the key of the phone. The relay, Apple and Google see how urgent it
/// is and whether it takes the place of an older one.
/// </summary>
internal static class PushMessage
{
    /// <summary>What the relay takes (spec PSH §3.6).</summary>
    public const int MaxEncrypted = 3072;

    private const byte Version = 1;
    private const int NonceLength = 12;
    private const int TagLength = 16;

    /// <summary>The most bytes of text that fit, with what the encryption adds and as base64url.</summary>
    public const int MaxText = (MaxEncrypted / 4 * 3) - 1 - NonceLength - TagLength;

    private static readonly JsonSerializerOptions _readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The id of a message on one phone: the same whenever it is sent again, so that the phone shows it once.</summary>
    public static Guid Id(Guid message, Guid phone)
    {
        Span<byte> both = stackalloc byte[32];
        message.TryWriteBytes(both, bigEndian: true, out _);
        phone.TryWriteBytes(both[16..], bigEndian: true, out _);
        return new Guid(SHA256.HashData(both).AsSpan(0, 16), bigEndian: true);
    }

    /// <summary>
    /// A newer message takes the place of an older one only when both are about the same alarm, are as urgent, and both call for somebody, or both tell of a
    /// change. The relay cannot tell from it which alarm it is, nor that two phones were told of the same one.
    /// </summary>
    public static string? CollapseKey(ChannelMessage message, ReadOnlySpan<byte> phoneKey)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.AlarmId is not { } alarm || message.Kind is not { IsAlarm: true } kind || kind == NotificationKind.AlarmSummary)
        {
            return null;
        }

        Span<byte> key = stackalloc byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, phoneKey, key, [], "watchpoint-push-collapse/1"u8);
        return Base64Url.EncodeToString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{alarm.Value:D}\n{RelayKind(kind)}\n{message.Priority}")));
    }

    /// <summary>How the relay calls the kind: from it comes the general text.</summary>
    public static string RelayKind(NotificationKind? kind) => kind switch
    {
        null => "test",
        { IsAlarm: false } => "notice",
        { } k when k == NotificationKind.AlarmAcknowledged || k == NotificationKind.AlarmResolved || k == NotificationKind.AlarmClosed => "alarmChanged",
        _ => "alarm",
    };

    /// <summary>How long a message is of use to somebody who did not have it yet.</summary>
    public static TimeSpan UseFor(NotificationKind? kind) => kind switch
    {
        null => TimeSpan.FromMinutes(5),
        { IsAlarm: true } => TimeSpan.FromHours(4),
        _ => TimeSpan.FromDays(1),
    };

    public static string RelayPriority(NotificationPriority priority) => priority switch
    {
        NotificationPriority.Critical => "critical",
        NotificationPriority.High => "high",
        _ => "normal",
    };

    /// <summary>The text for the phone, shortened until it fits: first the body, then the title.</summary>
    public static byte[] Text(ChannelMessage message, string site, bool detailed, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(message);
        var (title, body) = (message.Subject ?? string.Empty, message.Body);
        byte[] Make(string t, string b, string s) => Encoding.UTF8.GetBytes(new JsonObject
        {
            ["kind"] = message.Kind?.Value ?? "test",
            ["title"] = t,
            ["body"] = b,
            ["site"] = s,
            ["alarm"] = message.AlarmId is { } alarm ? alarm.Value.ToString("D") : null,
            ["priority"] = RelayPriority(message.Priority),
            ["at"] = (message.CreatedAt ?? now).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
            ["language"] = message.Culture,
            ["screen"] = detailed ? "detailed" : "general",
        }.ToJsonString(_readable));
        bool Fits(byte[] text) => text.Length <= MaxText;

        if (Make(title, body, site) is var whole && Fits(whole))
        {
            return whole;
        }

        if (Fits(Make(title, string.Empty, site)))
        {
            return Make(title, Shorten(body, b => Fits(Make(title, b, site))), site);
        }

        site = Shorten(site, s => s.Length <= 100);
        return Make(Shorten(title, t => Fits(Make(t, string.Empty, site))), string.Empty, site);
    }

    /// <summary>Version (1 byte), nonce (12), text, tag (16) with AES-256-GCM, bound to the phone and to this message.</summary>
    public static string Seal(ReadOnlySpan<byte> text, ReadOnlySpan<byte> key, Guid phone, Guid id) => Seal(text, key, phone, id, RandomNumberGenerator.GetBytes(NonceLength));

    /// <summary>With a given nonce, for the examples of the spec. A nonce must never be used twice with one key.</summary>
    internal static string Seal(ReadOnlySpan<byte> text, ReadOnlySpan<byte> key, Guid phone, Guid id, ReadOnlySpan<byte> nonce)
    {
        var sealed_ = new byte[1 + NonceLength + text.Length + TagLength];
        sealed_[0] = Version;
        nonce.CopyTo(sealed_.AsSpan(1));
        using var aes = new AesGcm(key, TagLength);
        aes.Encrypt(nonce, text, sealed_.AsSpan(1 + NonceLength, text.Length), sealed_.AsSpan(1 + NonceLength + text.Length), Bound(phone, id));
        return Base64Url.EncodeToString(sealed_);
    }

    /// <summary>What the phone does with it.</summary>
    internal static byte[] Open(string encrypted, ReadOnlySpan<byte> key, Guid phone, Guid id)
    {
        var all = Base64Url.DecodeFromChars(encrypted);
        if (all.Length < 1 + NonceLength + TagLength || all[0] != Version)
        {
            throw new CryptographicException("Another version.");
        }

        var text = new byte[all.Length - 1 - NonceLength - TagLength];
        using var aes = new AesGcm(key, TagLength);
        aes.Decrypt(all.AsSpan(1, NonceLength), all.AsSpan(1 + NonceLength, text.Length), all.AsSpan(1 + NonceLength + text.Length), text, Bound(phone, id));
        return text;
    }

    private static byte[] Bound(Guid phone, Guid id) => Encoding.UTF8.GetBytes($"watchpoint-push/1\n{phone:D}\n{id:D}");

    /// <summary>The longest beginning that fits, cut between two characters as a person sees them.</summary>
    private static string Shorten(string text, Func<string, bool> fits)
    {
        if (fits(text))
        {
            return text;
        }

        var starts = System.Globalization.StringInfo.ParseCombiningCharacters(text);
        var (low, high) = (0, starts.Length - 1);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            (low, high) = fits(text[..starts[middle]] + "…") ? (middle, high) : (low, middle - 1);
        }

        return low == 0 ? string.Empty : text[..starts[low]] + "…";
    }
}
