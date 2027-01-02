namespace Watchpoint.Notifications.Contracts;

/// <summary>Error codes of the notifications module (spec NOT §13).</summary>
public static class NotificationErrors
{
    /// <summary>The request is malformed (kind, recipients, model).</summary>
    public const string RequestInvalid = "notifications.request.invalid";

    /// <summary>The channel instance does not exist.</summary>
    public const string ChannelNotFound = "notifications.channel.not_found";

    /// <summary>The channel instance cannot deliver (not configured, disabled).</summary>
    public const string ChannelUnavailable = "notifications.channel.unavailable";

    /// <summary>A channel instance's settings are invalid.</summary>
    public const string ChannelInvalid = "notifications.channel.invalid";

    /// <summary>A template is invalid (args placeholder, line).</summary>
    public const string TemplateInvalid = "notifications.template.invalid";

    /// <summary>The template does not exist.</summary>
    public const string TemplateNotFound = "notifications.template.not_found";

    /// <summary>The recipient has no address for the channel.</summary>
    public const string RecipientNoAddress = "notifications.recipient.no_address";

    /// <summary>The address is not verified.</summary>
    public const string AddressUnverified = "notifications.address.unverified";

    /// <summary>The address is malformed.</summary>
    public const string AddressInvalid = "notifications.address.invalid";

    /// <summary>Ad-hoc addresses need <c>config.notifications.edit</c>.</summary>
    public const string AddressForbidden = "notifications.address.forbidden";

    /// <summary>A quota is exhausted.</summary>
    public const string QuotaExceeded = "notifications.quota.exceeded";

    /// <summary>A provider callback's signature is invalid.</summary>
    public const string CallbackInvalidSignature = "notifications.callback.invalid_signature";

    /// <summary>The GSM modem is not ready.</summary>
    public const string ModemNotReady = "notifications.modem.not_ready";

    /// <summary>The message does not exist.</summary>
    public const string MessageNotFound = "notifications.message.not_found";

    /// <summary>The message is not a dead letter (retry/discard).</summary>
    public const string MessageNotDeadLetter = "notifications.message.not_dead_letter";

    /// <summary>The reason of a warning that waited is gone: it was not sent (kept with the message).</summary>
    public const string NoLongerDue = "notifications.message.no_longer_due";

    /// <summary>The contact does not exist.</summary>
    public const string ContactNotFound = "notifications.contact.not_found";

    /// <summary>The contact is invalid.</summary>
    public const string ContactInvalid = "notifications.contact.invalid";

    /// <summary>The contact is named by an on-call roster and cannot be deleted.</summary>
    public const string ContactInUse = "notifications.contact.in_use";

    /// <summary>The roster does not exist.</summary>
    public const string RosterNotFound = "notifications.roster.not_found";

    /// <summary>The roster is invalid (args <c>reason</c>).</summary>
    public const string RosterInvalid = "notifications.roster.invalid";

    /// <summary>An alarm rule sends to the roster, which cannot be deleted (args <c>reason</c>, the names of the rules).</summary>
    public const string RosterInUse = "notifications.roster.in_use";

    /// <summary>The subscription does not exist.</summary>
    public const string SubscriptionNotFound = "notifications.subscription.not_found";

    /// <summary>The subscription is invalid.</summary>
    public const string SubscriptionInvalid = "notifications.subscription.invalid";

    /// <summary>The quiet-hours calendar does not exist or is being deleted (args calendar).</summary>
    public const string CalendarUnknown = "notifications.calendar.unknown";

    /// <summary>No verification is pending, or it expired.</summary>
    public const string VerificationExpired = "notifications.verification.expired";

    /// <summary>The verification code is wrong.</summary>
    public const string VerificationInvalidCode = "notifications.verification.invalid_code";

    /// <summary>Too many wrong codes: start again.</summary>
    public const string VerificationTooManyAttempts = "notifications.verification.too_many_attempts";

    /// <summary>The preview has no sample data (no alarm yet).</summary>
    public const string PreviewNoSample = "notifications.preview.no_sample";

    /// <summary>The site is not registered at the push relay (spec PSH §4.2).</summary>
    public const string PushNotRegistered = "notifications.push.not_registered";

    /// <summary>The settings name no push relay.</summary>
    public const string PushNoRelay = "notifications.push.no_relay";

    /// <summary>The key of the installation cannot be had.</summary>
    public const string PushNoKey = "notifications.push.no_key";

    /// <summary>The push relay gives no answer.</summary>
    public const string PushUnreachable = "notifications.push.unreachable";

    /// <summary>The registration code is not good: for another installation, too old, or not complete.</summary>
    public const string PushCodeRefused = "notifications.push.code_refused";

    /// <summary>The licence was taken back; after a new one the site needs a new code.</summary>
    public const string PushLicenceRevoked = "notifications.push.licence_revoked";

    /// <summary>The operator of the push relay switched the site off.</summary>
    public const string PushSiteDisabled = "notifications.push.site_disabled";

    /// <summary>The clock of this node is wrong.</summary>
    public const string PushClock = "notifications.push.clock";

    /// <summary>The push relay refuses the site.</summary>
    public const string PushRefused = "notifications.push.refused";

    /// <summary>The user, or the site, has too many phones.</summary>
    public const string PushTooManyPhones = "notifications.push.too_many_phones";

    /// <summary>What the app said of its phone is not complete.</summary>
    public const string PushPhoneInvalid = "notifications.push.phone_invalid";

    /// <summary>The relay does not know the phone yet.</summary>
    public const string PushPending = "notifications.push.pending";

    /// <summary>The relay did not hand the message over, or nobody knows; it is tried again in the background.</summary>
    public const string PushNotHandedOver = "notifications.push.not_handed_over";

    /// <summary>More messages than the site, or the phone, may get.</summary>
    public const string PushThrottled = "notifications.push.throttled";

    /// <summary>The app is not on the phone any more.</summary>
    public const string PushPhoneGone = "notifications.push.phone_gone";
}
