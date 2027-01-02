using System.Text.Json;
using System.Text.RegularExpressions;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal.Channels.Sms;
using Watchpoint.Notifications.Internal.Templates;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Notifications.Internal.Configuration;

/// <summary>A problem of a configuration document: JSON pointer, error code and reason.</summary>
internal sealed record DocumentProblem(string Path, string Code, string Reason);

/// <summary>
/// Validates channel instances (CFG <c>notifications.channel</c>, spec NOT §7.1, §8): instance id, e-mail and webhook settings, TLS options,
/// SMS settings, and that the secrets they name exist in SEC.
/// </summary>
internal sealed partial class ChannelValidator(ISecretVault? vault)
{
    public async Task<IReadOnlyList<DocumentProblem>> ValidateAsync(ChannelDocument? document, CancellationToken ct)
    {
        var problems = new List<DocumentProblem>();
        if (document is null)
        {
            Add(problems, string.Empty, "missing");
            return problems;
        }

        if (document.InstanceId is null || !InstanceRegex().IsMatch(document.InstanceId))
        {
            Add(problems, "/instanceId", "instance_id");
        }

        var secrets = new List<(string Path, SecretId Id)>();
        switch (document.Kind)
        {
            case ChannelKind.Email when document.Email is { } email:
                Email(email, problems, secrets);
                break;
            case ChannelKind.Webhook when document.Webhook is { } webhook:
                Webhook(webhook, problems, secrets);
                break;
            case ChannelKind.Sms when document.Sms is { } sms:
                Sms(sms, problems, secrets);
                break;
            case ChannelKind.Push:
                break; // Everything it needs comes with the registration of the site (PSH §4.2).
            case ChannelKind.Email:
                Add(problems, "/email", "missing");
                break;
            case ChannelKind.Webhook:
                Add(problems, "/webhook", "missing");
                break;
            case ChannelKind.Sms:
                Add(problems, "/sms", "missing");
                break;
            default:
                Add(problems, "/kind", "unsupported");
                break;
        }

        foreach (var (field, value) in new[] { ("perHour", document.Quota?.PerHour), ("perDay", document.Quota?.PerDay), ("perRecipientPerHour", document.Quota?.PerRecipientPerHour) })
        {
            if (value < 1)
            {
                Add(problems, "/quota/" + field, "out_of_range");
            }
        }

        foreach (var (path, id) in secrets)
        {
            if (vault is not null && !(await vault.GetMetadataAsync(id, ct).ConfigureAwait(false)).IsSuccess)
            {
                Add(problems, path, "secret_not_found");
            }
        }

        return problems;
    }

    private static void Email(EmailSettings e, List<DocumentProblem> problems, List<(string, SecretId)> secrets)
    {
        if (string.IsNullOrWhiteSpace(e.Host))
        {
            Add(problems, "/email/host", "missing");
        }

        if (e.Port is < 1 or > 65535)
        {
            Add(problems, "/email/port", "out_of_range");
        }

        if (e.From is null || !EmailRegex().IsMatch(e.From))
        {
            Add(problems, "/email/from", "address");
        }

        if (e.ReplyTo is { } replyTo && !EmailRegex().IsMatch(replyTo))
        {
            Add(problems, "/email/replyTo", "address");
        }

        if (e.Security == SmtpSecurity.None && !e.AllowInsecure)
        {
            Add(problems, "/email/security", "insecure_not_allowed");
        }

        if (e.SessionMaxMessages < 1 || e.SessionMaxSeconds < 1)
        {
            Add(problems, "/email/sessionMaxMessages", "out_of_range");
        }

        switch (e.Authentication)
        {
            case SmtpAuthentication.Password when e.Password is not { } password:
                Add(problems, "/email/password", "missing");
                break;
            case SmtpAuthentication.Password:
                secrets.Add(("/email/password", e.Password.Value));
                break;
            case SmtpAuthentication.OAuth2 when e.OAuth is not { } oauth:
                Add(problems, "/email/oAuth", "missing");
                break;
            case SmtpAuthentication.OAuth2:
                var o = e.OAuth;
                if (o.Provider is not ("microsoft365" or "google" or "generic"))
                {
                    Add(problems, "/email/oAuth/provider", "unsupported");
                }

                if (string.IsNullOrWhiteSpace(o.ClientId))
                {
                    Add(problems, "/email/oAuth/clientId", "missing");
                }

                if (o.Provider == "generic" && !Uri.TryCreate(o.TokenEndpoint, UriKind.Absolute, out _))
                {
                    Add(problems, "/email/oAuth/tokenEndpoint", "missing");
                }

                if (o.ClientSecret is null && o.RefreshToken is null)
                {
                    Add(problems, "/email/oAuth/clientSecret", "missing");
                }

                if (o.ClientSecret is { } cs)
                {
                    secrets.Add(("/email/oAuth/clientSecret", cs));
                }

                if (o.RefreshToken is { } rt)
                {
                    secrets.Add(("/email/oAuth/refreshToken", rt));
                }

                break;
        }

        Tls(e.Tls, "/email/tls", problems);
    }

    private static void Webhook(WebhookSettings w, List<DocumentProblem> problems, List<(string, SecretId)> secrets)
    {
        if (!Uri.TryCreate(w.Url, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp))
        {
            Add(problems, "/webhook/url", "url");
        }
        else if (url.Scheme == Uri.UriSchemeHttp && !w.AllowHttp)
        {
            Add(problems, "/webhook/url", "insecure_not_allowed");
        }

        if (w.Preset is not ("generic" or "teams" or "slack"))
        {
            Add(problems, "/webhook/preset", "unsupported");
        }

        if (w.TimeoutSeconds is < 1 or > 120)
        {
            Add(problems, "/webhook/timeoutSeconds", "out_of_range");
        }

        if (w.BodyTemplate is { } body && TemplateParser.Parse(body).Problems.Count > 0)
        {
            Add(problems, "/webhook/bodyTemplate", "template");
        }

        if (w.SigningSecret is { } secret)
        {
            secrets.Add(("/webhook/signingSecret", secret));
        }

        Tls(w.Tls, "/webhook/tls", problems);
    }

    private static void Sms(SmsSettings s, List<DocumentProblem> problems, List<(string, SecretId)> secrets)
    {
        if (s.Provider == SmsProviders.Modem)
        {
            Modem(s, problems, secrets);
            return;
        }

        var generic = s.Provider == SmsProviders.Generic;
        if (SmsProviders.Find(s.Provider) is null)
        {
            Add(problems, "/sms/provider", "unsupported");
            return;
        }

        if (generic)
        {
            Gateway(s, problems);
        }
        else
        {
            foreach (var (field, missing) in new[] { ("from", string.IsNullOrWhiteSpace(s.From)), ("account", string.IsNullOrWhiteSpace(s.Account)), ("secret", s.Secret is null) })
            {
                if (missing)
                {
                    Add(problems, "/sms/" + field, "missing");
                }
            }
        }

        if (s.Url is { } url || generic)
        {
            Address(s.Url is null ? null : SmsText.Fill(s.Url, SmsText.Samples, json: false), s.AllowHttp, "/sms/url", problems);
        }

        if (s.CallbackUrl is { } callback)
        {
            Address(callback, s.AllowHttp, "/sms/callbackUrl", problems);
            if (s.SigningSecret is null && s.Provider != SmsProviders.Twilio)
            {
                Add(problems, "/sms/signingSecret", "missing");
            }
        }

        if (s.TimeoutSeconds is < 1 or > 60)
        {
            Add(problems, "/sms/timeoutSeconds", "out_of_range");
        }

        foreach (var (field, id) in new[] { ("secret", s.Secret), ("signingSecret", s.SigningSecret) })
        {
            if (id is { } secret)
            {
                secrets.Add(("/sms/" + field, secret));
            }
        }

        Tls(s.Tls, "/sms/tls", problems);
    }

    /// <summary>A modem is at a serial port of a node that is named, or behind a gateway; never both.</summary>
    private static void Modem(SmsSettings s, List<DocumentProblem> problems, List<(string, SecretId)> secrets)
    {
        if (s.Modem is not { } m)
        {
            Add(problems, "/sms/modem", "missing");
            return;
        }

        if (string.IsNullOrWhiteSpace(m.Host))
        {
            if (string.IsNullOrWhiteSpace(m.Node))
            {
                Add(problems, "/sms/modem/node", "missing");
            }

            if (!SerialPortRegex().IsMatch(m.Port ?? string.Empty))
            {
                Add(problems, "/sms/modem/port", "serial_port");
            }

            if (m.Baud is < 300 or > 4_000_000)
            {
                Add(problems, "/sms/modem/baud", "out_of_range");
            }

            if (m.Parity is not ("none" or "even" or "odd"))
            {
                Add(problems, "/sms/modem/parity", "unsupported");
            }

            if (m.FlowControl is not ("none" or "hardware" or "software"))
            {
                Add(problems, "/sms/modem/flowControl", "unsupported");
            }
        }
        else
        {
            if (Uri.CheckHostName(m.Host) == UriHostNameType.Unknown)
            {
                Add(problems, "/sms/modem/host", "host");
            }

            if (m.TcpPort is < 1 or > 65535)
            {
                Add(problems, "/sms/modem/tcpPort", "out_of_range");
            }

            if (m.Port is not null || m.Node is not null)
            {
                Add(problems, "/sms/modem/port", "with_host");
            }
        }

        if (s.Secret is { } pin)
        {
            secrets.Add(("/sms/secret", pin));
        }
    }

    /// <summary>What only a generic gateway has.</summary>
    private static void Gateway(SmsSettings s, List<DocumentProblem> problems)
    {
        var url = s.Url ?? string.Empty;
        if (SmsText.Placeholders(url).Any(p => p == "secret" || !SmsText.Samples.ContainsKey(p)) || !HostRegex().IsMatch(url))
        {
            // The secret would end up in logs, and a number must not choose the host.
            Add(problems, "/sms/url", "template");
        }

        if (s.Method is not ("POST" or "PUT" or "GET"))
        {
            Add(problems, "/sms/method", "unsupported");
        }

        if (s.Format is not ("json" or "form"))
        {
            Add(problems, "/sms/format", "unsupported");
        }

        var body = s.Method == "GET" ? string.Empty : s.BodyTemplate ?? string.Empty;
        var used = SmsText.Placeholders(body).ToList();
        var carries = used.Concat(SmsText.Placeholders(url)).ToList();
        if (used.Exists(p => !SmsText.Samples.ContainsKey(p)) || !carries.Contains("text") || !(carries.Contains("to") || carries.Contains("toDigits")) || (body.Length > 0 && s.Format == "json" && !IsJson(SmsText.Fill(body, SmsText.Samples, json: true))))
        {
            Add(problems, "/sms/bodyTemplate", "template");
        }

        if (s.Authentication is not ("none" or "basic" or "header"))
        {
            Add(problems, "/sms/authentication", "unsupported");
        }
        else if (s.Secret is null && (s.Authentication != "none" || used.Contains("secret")))
        {
            Add(problems, "/sms/secret", "missing");
        }

        if (s.Authentication == "header" && !HeaderRegex().IsMatch(s.AuthHeader ?? string.Empty))
        {
            Add(problems, "/sms/authHeader", "header");
        }

        if (s.Headers?.Keys.Any(h => !HeaderRegex().IsMatch(h) || h.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) == true)
        {
            // A password belongs into the vault, not into a header that everybody who sees the settings can read.
            Add(problems, "/sms/headers", "header");
        }
    }

    private static void Address(string? value, bool allowHttp, string path, List<DocumentProblem> problems)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp) || url.UserInfo.Length > 0)
        {
            Add(problems, path, "url");
        }
        else if (url.Scheme == Uri.UriSchemeHttp && !allowHttp)
        {
            Add(problems, path, "insecure_not_allowed");
        }
    }

    private static bool IsJson(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void Tls(TlsSettings? tls, string path, List<DocumentProblem> problems)
    {
        switch (tls?.Mode)
        {
            case null or "system":
                break;
            case "customCa" when string.IsNullOrWhiteSpace(tls.CaPem) || !tls.CaPem.Contains("BEGIN CERTIFICATE", StringComparison.Ordinal):
                Add(problems, path + "/caPem", "missing");
                break;
            case "pin" when tls.PinSha256 is not { } pin || !PinRegex().IsMatch(pin.Replace(":", string.Empty, StringComparison.Ordinal)):
                Add(problems, path + "/pinSha256", "pin");
                break;
            case "customCa" or "pin":
                break;
            default:
                Add(problems, path + "/mode", "unsupported");
                break;
        }
    }

    private static void Add(List<DocumentProblem> problems, string path, string reason) => problems.Add(new DocumentProblem(path, NotificationErrors.ChannelInvalid, reason));

    [GeneratedRegex("^[a-z][a-z0-9-]{1,63}$")]
    private static partial Regex InstanceRegex();

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    internal static partial Regex EmailRegex();

    /// <summary>An address whose host is fixed.</summary>
    [GeneratedRegex("^https?://[^/{?#]+([/?].*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex HostRegex();

    [GeneratedRegex(@"^(COM[1-9][0-9]{0,2}|/dev/(?!.*\.\.)[A-Za-z0-9._:/-]{1,200})\z")]
    private static partial Regex SerialPortRegex();

    [GeneratedRegex(@"^[A-Za-z0-9-]{1,64}\z")]
    private static partial Regex HeaderRegex();

    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex PinRegex();

    [GeneratedRegex(@"^\+[1-9][0-9]{6,14}\z")]
    internal static partial Regex PhoneRegex();
}
