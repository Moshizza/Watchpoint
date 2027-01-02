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
    QuotaSettings? Quota = null, SmsSettings? Sms = null, PushSettings? Push = null);

/// <summary>Settings of mobile push (spec PSH §4.4).</summary>
/// <param name="Detailed">Whether a locked screen shows what a message says; otherwise only that there is one.</param>
internal sealed record PushSettings(bool Detailed = false);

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

/// <summary>Settings of an SMS channel: over HTTP (spec NOT §9.1) or through a modem (§9.2).</summary>
/// <param name="Provider"><c>generic</c>, <c>twilio</c>, <c>vonage</c> or <c>modem</c>.</param>
/// <param name="From">The sender: a number, a name, or a Twilio messaging service.</param>
/// <param name="Account">Twilio: the account SID. Vonage: the API key.</param>
/// <param name="Username">The name for basic authentication; Twilio: the SID of an API key, when the secret is not the auth token.</param>
/// <param name="Secret">The password, token or API secret (SEC); of a modem: the PIN of its SIM.</param>
/// <param name="SigningSecret">What delivery reports are signed with (SEC); Twilio: the auth token, when <paramref name="Secret"/> is not.</param>
/// <param name="CallbackUrl">The public address of this site for delivery reports; none = no reports.</param>
/// <param name="Short">Only the priority and "open Watchpoint": no title, device or place leaves the site.</param>
/// <param name="Url">The address of the service; Twilio and Vonage have one.</param>
/// <param name="AllowHttp">Allows an address without TLS.</param>
/// <param name="Method"><c>POST</c>, <c>PUT</c> or <c>GET</c> (generic).</param>
/// <param name="Format"><c>json</c> or <c>form</c> (generic).</param>
/// <param name="BodyTemplate">The body with <c>{{to}}</c>, <c>{{text}}</c>… (generic).</param>
/// <param name="Authentication"><c>none</c>, <c>basic</c> or <c>header</c> (generic).</param>
/// <param name="AuthHeader">The header of the secret.</param>
/// <param name="AuthScheme">A word before the secret, e.g. <c>Bearer</c>.</param>
/// <param name="Headers">Other headers.</param>
/// <param name="SuccessPath">Where the answer says that the message was taken, e.g. <c>messages.0.status</c>; none = the HTTP status decides.</param>
/// <param name="SuccessValues">The good values there; none = any but empty and <c>false</c>.</param>
/// <param name="IdPath">Where the answer has the provider's id.</param>
/// <param name="TimeoutSeconds">How long to wait for the answer.</param>
/// <param name="Tls">TLS options.</param>
/// <param name="Modem">The modem.</param>
internal sealed record SmsSettings(
    string Provider,
    string? From = null,
    string? Account = null,
    string? Username = null,
    SecretId? Secret = null,
    SecretId? SigningSecret = null,
    string? CallbackUrl = null,
    bool Short = false,
    string? Url = null,
    bool AllowHttp = false,
    string Method = "POST",
    string Format = "json",
    string? BodyTemplate = null,
    string Authentication = "none",
    string AuthHeader = "Authorization",
    string? AuthScheme = null,
    IReadOnlyDictionary<string, string>? Headers = null,
    string? SuccessPath = null,
    IReadOnlyList<string>? SuccessValues = null,
    string? IdPath = null,
    int TimeoutSeconds = 10,
    TlsSettings? Tls = null,
    ModemSettings? Modem = null);

/// <summary>Where a GSM modem is (spec NOT §9.2): at a serial port of one node, or behind a serial gateway that every node reaches.</summary>
/// <param name="Node">The name or the id of the node with the serial port.</param>
/// <param name="Port">The serial port, e.g. <c>/dev/ttyUSB0</c> or <c>COM3</c>.</param>
/// <param name="Baud">Its speed.</param>
/// <param name="Parity"><c>none</c>, <c>even</c> or <c>odd</c>.</param>
/// <param name="FlowControl"><c>none</c>, <c>hardware</c> or <c>software</c>.</param>
/// <param name="Host">The gateway, instead of node and port.</param>
/// <param name="TcpPort">Its TCP port.</param>
internal sealed record ModemSettings(string? Node = null, string? Port = null, int Baud = 115200, string Parity = "none", string FlowControl = "none", string? Host = null, int TcpPort = 0);
