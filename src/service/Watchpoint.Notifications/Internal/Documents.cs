using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;

namespace Watchpoint.Notifications.Internal;

/// <summary>The stored document of an external contact (CFG <c>notifications.contact</c>).</summary>
internal sealed record ContactDocument(string Name, string? Email, string? Phone, string? Language, string? TimeZone, IReadOnlyList<ChannelKind>? PreferredChannels, string? Notes)
{
    /// <summary>The fields that hold personal data (privacy erasure, redacted from audit details).</summary>
    public static IReadOnlyList<string> PersonalFields { get; } = ["name", "email", "phone", "notes"];
}

/// <summary>The stored document of a subscription.</summary>
internal sealed record SubscriptionDocument(IReadOnlyList<string> Kinds, SubscriptionFilterDocument? Filter, IReadOnlyList<ChannelKind>? Channels, string? QuietCalendar);

/// <summary>The stored filter of a subscription.</summary>
internal sealed record SubscriptionFilterDocument(NotificationPriority MinPriority = NotificationPriority.Low, IReadOnlyList<Guid>? Locations = null,
    IReadOnlyList<string>? Categories = null, IReadOnlyList<string>? DeviceTypes = null);

/// <summary>A user's notification settings: quiet hours, "deliver later", preferred channels per kind.</summary>
/// <param name="QuietCalendar">The SCH calendar of quiet hours.</param>
/// <param name="DeliverLater">Delay instead of drop during quiet hours; <see langword="null"/> uses the kind's default.</param>
/// <param name="PreferredChannels">Channels per kind (key <c>*</c> for every kind).</param>
internal sealed record UserNotificationSettings(string? QuietCalendar = null, bool? DeliverLater = null, IReadOnlyDictionary<string, IReadOnlyList<ChannelKind>>? PreferredChannels = null)
{
    public static UserNotificationSettings Default { get; } = new();

    public IReadOnlyList<ChannelKind> ChannelsFor(NotificationKind kind) =>
        PreferredChannels?.GetValueOrDefault(kind.Value) ?? PreferredChannels?.GetValueOrDefault("*") ?? [ChannelKind.Email];
}

/// <summary>SMTP transport security (spec NOT §8.1).</summary>
internal enum SmtpSecurity
{
    StartTls,
    SslOnConnect,
    None,
}

/// <summary>SMTP authentication.</summary>
internal enum SmtpAuthentication
{
    None,
    Password,
    OAuth2,
}

/// <summary>A channel instance (CFG <c>notifications.channel</c>).</summary>
internal sealed record ChannelDocument(string InstanceId, ChannelKind Kind, bool Enabled = true, bool IsDefault = false, EmailSettings? Email = null, WebhookSettings? Webhook = null,
    QuotaSettings? Quota = null);

/// <summary>The quotas of a channel instance (spec NOT §11); what is not set has the default of the kind.</summary>
/// <param name="PerHour">Messages in an hour.</param>
/// <param name="PerDay">Messages in a day (UTC); 20 % of them, at least 20, are kept for Critical.</param>
/// <param name="PerRecipientPerHour">Messages to one address in an hour.</param>
/// <param name="CriticalBeyondQuota">"Send and warn": Critical messages are sent also when the quota of the day is used up.</param>
internal sealed record QuotaSettings(int? PerHour = null, int? PerDay = null, int? PerRecipientPerHour = null, bool CriticalBeyondQuota = false);

/// <summary>TLS validation of a server certificate: <c>system</c>, <c>customCa</c> (PEM) or <c>pin</c> (SHA-256 of the public key, hex).</summary>
internal sealed record TlsSettings(string Mode = "system", string? CaPem = null, string? PinSha256 = null);

/// <summary>OAuth2 for SMTP: client credentials or refresh token (secrets in SEC).</summary>
internal sealed record OAuthSettings(string Provider, string ClientId, string? TenantId = null, string? TokenEndpoint = null, SecretId? ClientSecret = null,
    SecretId? RefreshToken = null, string? Scope = null);

/// <summary>SMTP channel settings (spec NOT §8.1).</summary>
internal sealed record EmailSettings(
    string Host,
    string From,
    int Port = 587,
    SmtpSecurity Security = SmtpSecurity.StartTls,
    bool AllowInsecure = false,
    SmtpAuthentication Authentication = SmtpAuthentication.None,
    string? Username = null,
    SecretId? Password = null,
    OAuthSettings? OAuth = null,
    string? FromName = null,
    string? ReplyTo = null,
    long MaxMessageBytes = 25 * 1024 * 1024,
    TlsSettings? Tls = null,
    string? MessageIdDomain = null,
    int SessionMaxMessages = 50,
    int SessionMaxSeconds = 60);

/// <summary>Webhook endpoint settings (spec NOT §8.2).</summary>
internal sealed record WebhookSettings(
    string Url,
    bool AllowHttp = false,
    IReadOnlyDictionary<string, string>? Headers = null,
    string? BodyTemplate = null,
    string Preset = "generic",
    SecretId? SigningSecret = null,
    int TimeoutSeconds = 10,
    TlsSettings? Tls = null);
