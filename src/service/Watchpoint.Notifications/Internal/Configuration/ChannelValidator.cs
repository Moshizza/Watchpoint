using System.Text.RegularExpressions;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal.Templates;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Notifications.Internal.Configuration;

/// <summary>A problem of a configuration document: JSON pointer, error code and reason.</summary>
internal sealed record DocumentProblem(string Path, string Code, string Reason);

/// <summary>
/// Validates channel instances (CFG <c>notifications.channel</c>, spec NOT §7.1, §8): instance id, e-mail and webhook settings, TLS options,
/// and that the secrets they name exist in SEC. SMS (T5.05) and push (M10) instances are not available yet.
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
            case ChannelKind.Email:
                Add(problems, "/email", "missing");
                break;
            case ChannelKind.Webhook:
                Add(problems, "/webhook", "missing");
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

    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex PinRegex();

    [GeneratedRegex(@"^\+[1-9][0-9]{6,14}$")]
    internal static partial Regex PhoneRegex();
}
