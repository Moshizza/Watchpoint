using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Contracts.Templates;
using Watchpoint.Notifications.Internal;
using Watchpoint.Notifications.Internal.Channels;
using Watchpoint.Notifications.Internal.Channels.Email;
using Watchpoint.Notifications.Internal.Channels.Webhook;
using Watchpoint.Notifications.Internal.Configuration;
using Watchpoint.Notifications.Internal.Storage;
using Xunit;
using static Watchpoint.Notifications.Tests.NotificationsHarness;

namespace Watchpoint.Notifications.Tests;

/// <summary>SMTP and webhook channels, presets, channel configuration and the test endpoint (spec NOT §7.1, §8, §12).</summary>
[Trait("layer", "U")]
[Trait("spec", "NOT")]
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class ChannelTests : IDisposable
{
    private readonly NotificationsHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static ChannelMessage Message(string? text = "Plain", string body = "<p>Html</p>", AlarmId? alarm = null, IReadOnlyList<FileId>? files = null) =>
        new(Guid.Parse("01940000-0000-7000-8000-000000000001"), "ada@example.com", "Ada", "Subject", body, text, "en", NotificationPriority.Critical, alarm, files);

    private static StoredChannel Email(EmailSettings settings) => new(Guid.NewGuid(), new ChannelDocument("email-default", ChannelKind.Email, Email: settings), 1);

    private SmtpChannel Smtp(EmailSettings settings, FakeSmtp smtp, IAttachmentSource? files = null, long maxAttachments = 20 * 1024 * 1024) =>
        new(Email(settings), smtp.Create, _h.Vault, null, files, maxAttachments, _h.Clock);

    [Fact]
    public async Task NOT_U_022_Smtp_mime_structure_headers_attachments_limit_and_inline_logo()
    {
        var a = FileId.New();
        var b = FileId.New();
        var files = new FakeFiles { [a] = new AttachmentContent("report.pdf", "application/pdf", new byte[15]), [b] = new AttachmentContent("big.bin", "application/octet-stream", new byte[10]) };
        var smtp = new FakeSmtp();
        var alarm = AlarmId.New();
        var settings = new EmailSettings("smtp.example.com", "alerts@site.example", FromName: "Watchpoint", ReplyTo: "ops@site.example", MessageIdDomain: "site.example");

        (await Smtp(settings, smtp, files, maxAttachments: 20).SendAsync(Message(alarm: alarm, files: [a, b]), Ct)).Outcome.ShouldBe(DeliveryOutcome.Sent);

        var mime = smtp.Sent.Single();
        mime.From.Mailboxes.Single().ShouldBe(new MailboxAddress("Watchpoint", "alerts@site.example"));
        mime.To.Mailboxes.Single().Address.ShouldBe("ada@example.com");
        mime.ReplyTo.Mailboxes.Single().Address.ShouldBe("ops@site.example");
        mime.MessageId.ShouldBe("01940000000070008000000000000001@site.example");
        mime.Headers["Auto-Submitted"].ShouldBe("auto-generated");
        mime.Headers["X-Watchpoint-Alarm"].ShouldBe(alarm.Value.ToString());
        mime.Headers["X-Watchpoint-Attachments-Omitted"].ShouldBe("1");
        mime.Priority.ShouldBe(MessagePriority.Urgent);

        var mixed = mime.Body.ShouldBeOfType<Multipart>();
        mixed.ContentType.MediaSubtype.ShouldBe("mixed");
        var alternative = mixed[0].ShouldBeOfType<MultipartAlternative>();
        alternative.TextBody!.Trim().ShouldBe("Plain");
        var related = alternative.OfType<MultipartRelated>().Single();
        related.OfType<TextPart>().Single().IsHtml.ShouldBeTrue();

        related.OfType<MimePart>().Single(p => p.ContentType.MediaType == "image").ContentId.ShouldBe(MimeBuilder.LogoContentId);
        mime.Attachments.Select(x => x.ContentDisposition!.FileName).ShouldBe(["report.pdf"]);

        // Text-only messages have no HTML part and no logo; too large messages are refused permanently.
        var plain = MimeBuilder.Build(settings, Message(text: null, body: "Just text"), [], 1000, _h.Clock.GetUtcNow());
        plain.Body.ShouldBeOfType<TextPart>().Text.ShouldBe("Just text");
        (await Smtp(settings with { MaxMessageBytes = 100 }, new FakeSmtp()).SendAsync(Message(), Ct)).Outcome.ShouldBe(DeliveryOutcome.Permanent);
    }

    [Fact]
    public async Task NOT_U_023_Smtp_security_modes_and_tls_validation_options()
    {
        var settings = new EmailSettings("smtp.example.com", "wp@example.com");
        SmtpChannel.SocketOptions(settings).ShouldBe(SecureSocketOptions.StartTls);
        SmtpChannel.SocketOptions(settings with { Security = SmtpSecurity.SslOnConnect }).ShouldBe(SecureSocketOptions.SslOnConnect);
        SmtpChannel.SocketOptions(settings with { Security = SmtpSecurity.None }).ShouldBeNull();
        SmtpChannel.SocketOptions(settings with { Security = SmtpSecurity.None, AllowInsecure = true }).ShouldBe(SecureSocketOptions.None);

        var smtp = new FakeSmtp();
        var refused = await Smtp(settings with { Security = SmtpSecurity.None }, smtp).SendAsync(Message(), Ct);
        (refused.Outcome, refused.Error).ShouldBe((DeliveryOutcome.Permanent, "security none is not allowed"));
        smtp.Connects.ShouldBe(0);
        await Smtp(settings with { Security = SmtpSecurity.SslOnConnect, Port = 465 }, smtp).SendAsync(Message(), Ct);
        smtp.LastConnect.ShouldBe(("smtp.example.com", 465, SecureSocketOptions.SslOnConnect, false));
        await Smtp(settings with { Tls = new TlsSettings("pin", PinSha256: new string('a', 64)) }, smtp).SendAsync(Message(), Ct);
        smtp.LastConnect.Validation.ShouldBeTrue();

        // SMTP replies: 5xx permanent, 4xx and connection problems transient.
        SmtpChannel.Classify(new SmtpCommandException(SmtpErrorCode.RecipientNotAccepted, SmtpStatusCode.MailboxUnavailable, "no")).ShouldBe(DeliveryOutcome.Permanent);
        SmtpChannel.Classify(new SmtpCommandException(SmtpErrorCode.MessageNotAccepted, SmtpStatusCode.MailboxBusy, "busy")).ShouldBe(DeliveryOutcome.Transient);
        SmtpChannel.Classify(new IOException("reset")).ShouldBe(DeliveryOutcome.Transient);
        SmtpChannel.Classify(new AuthenticationException("bad")).ShouldBe(DeliveryOutcome.Transient);

        using var caKey = RSA.Create(2048);
        var caRequest = new CertificateRequest("CN=Test CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var ca = caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        using var leafKey = RSA.Create(2048);
        var leafRequest = new CertificateRequest("CN=smtp.example.com", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var leaf = leafRequest.Create(ca, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(10), [1, 2, 3, 4]);
        using var otherKey = RSA.Create(2048);
        using var other = new CertificateRequest("CN=Other CA", otherKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

        TlsValidation.Validate(new TlsSettings("pin", PinSha256: TlsValidation.Pin(leaf)), leaf, SslPolicyErrors.RemoteCertificateChainErrors).ShouldBeTrue();
        TlsValidation.Validate(new TlsSettings("pin", PinSha256: TlsValidation.Pin(other)), leaf, SslPolicyErrors.None).ShouldBeFalse();
        TlsValidation.Validate(new TlsSettings("customCa", CaPem: ca.ExportCertificatePem()), leaf, SslPolicyErrors.RemoteCertificateChainErrors).ShouldBeTrue();
        TlsValidation.Validate(new TlsSettings("customCa", CaPem: other.ExportCertificatePem()), leaf, SslPolicyErrors.RemoteCertificateChainErrors).ShouldBeFalse();
        TlsValidation.Validate(new TlsSettings("customCa", CaPem: ca.ExportCertificatePem()), leaf, SslPolicyErrors.RemoteCertificateNameMismatch).ShouldBeFalse();
        TlsValidation.Validate(new TlsSettings(), leaf, SslPolicyErrors.RemoteCertificateChainErrors).ShouldBeFalse();
        TlsValidation.Validate(new TlsSettings(), leaf, SslPolicyErrors.None).ShouldBeTrue();
        TlsValidation.Callback(new TlsSettings()).ShouldBeNull();
    }

    [Fact]
    public async Task NOT_U_024_Smtp_oauth2_token_acquisition_and_refresh()
    {
        var calls = 0;
        using var handler = new RecordingHandler(_ => RecordingHandler.Status(HttpStatusCode.OK,
            $$"""{"access_token":"token-{{++calls}}","expires_in":3600,"refresh_token":"rotated-{{calls}}"}"""));
        var clientSecret = _h.Vault.Add("s3cret");
        var refresh = _h.Vault.Add("refresh-0");
        using var provider = new OAuthTokenProvider(new HttpClient(handler), _h.Vault, new Secrets.Contracts.SecretOwner("Notifications", null), _h.Clock);

        var credentials = new OAuthSettings("microsoft365", "client-1", TenantId: "contoso", ClientSecret: clientSecret);
        OAuthTokenProvider.Endpoint(credentials).ShouldBe("https://login.microsoftonline.com/contoso/oauth2/v2.0/token");
        OAuthTokenProvider.Endpoint(new OAuthSettings("google", "c")).ShouldBe("https://oauth2.googleapis.com/token");
        OAuthTokenProvider.Endpoint(new OAuthSettings("generic", "c", TokenEndpoint: "https://idp.example/token")).ShouldBe("https://idp.example/token");

        (await provider.GetAsync(credentials, Ct)).ShouldBe("token-1");
        (await provider.GetAsync(credentials, Ct)).ShouldBe("token-1"); // cached
        handler.Requests.Count.ShouldBe(1);
        handler.Requests[0].Body.ShouldContain("grant_type=client_credentials");
        handler.Requests[0].Body.ShouldContain("client_secret=s3cret");
        handler.Requests[0].Body.ShouldContain("scope=https%3A%2F%2Foutlook.office365.com%2F.default");

        _h.Clock.Advance(TimeSpan.FromMinutes(59) + TimeSpan.FromSeconds(1)); // within a minute of expiry
        (await provider.GetAsync(credentials, Ct)).ShouldBe("token-2");

        provider.Invalidate();
        var refreshing = new OAuthSettings("generic", "client-1", TokenEndpoint: "https://idp.example/token", RefreshToken: refresh);
        (await provider.GetAsync(refreshing, Ct)).ShouldBe("token-3");
        handler.Requests[^1].Body.ShouldContain("grant_type=refresh_token");
        handler.Requests[^1].Body.ShouldContain("refresh_token=refresh-0");
        Encoding.UTF8.GetString(_h.Vault.Secrets[refresh]).ShouldBe("rotated-3");

        // The channel authenticates with the token.
        var smtp = new FakeSmtp();
        var channel = new SmtpChannel(Email(new EmailSettings("smtp.office365.com", "wp@contoso.com", Authentication: SmtpAuthentication.OAuth2, OAuth: credentials)),
            smtp.Create, _h.Vault, provider, null, 1000, _h.Clock);
        await channel.SendAsync(Message(), Ct);
        smtp.OAuthTokens.ShouldBe(["token-3"]); // the cached token of the provider
    }

    [Fact]
    public async Task NOT_U_025_Smtp_session_reuse_limits()
    {
        var password = _h.Vault.Add("pw");
        var smtp = new FakeSmtp();
        var channel = Smtp(new EmailSettings("smtp.example.com", "wp@example.com", Authentication: SmtpAuthentication.Password, Username: "wp", Password: password,
            SessionMaxMessages: 2, SessionMaxSeconds: 60), smtp);

        for (var i = 0; i < 5; i++)
        {
            await channel.SendAsync(Message(), Ct);
        }

        smtp.Connects.ShouldBe(3);
        smtp.Logins.ShouldBe([("wp", "pw"), ("wp", "pw"), ("wp", "pw")]);
        channel.Connections.ShouldBe(3);

        var timed = Smtp(new EmailSettings("smtp.example.com", "wp@example.com", SessionMaxMessages: 50, SessionMaxSeconds: 60), smtp = new FakeSmtp());
        await timed.SendAsync(Message(), Ct);
        _h.Clock.Advance(TimeSpan.FromSeconds(30));
        await timed.SendAsync(Message(), Ct);
        smtp.Connects.ShouldBe(1);
        _h.Clock.Advance(TimeSpan.FromSeconds(31));
        await timed.SendAsync(Message(), Ct);
        smtp.Connects.ShouldBe(2);

        // A failed send drops the session: the next message reconnects.
        smtp.FailNext = new SmtpCommandException(SmtpErrorCode.MessageNotAccepted, SmtpStatusCode.ServiceNotAvailable, "closing");
        (await timed.SendAsync(Message(), Ct)).Outcome.ShouldBe(DeliveryOutcome.Transient);
        await timed.SendAsync(Message(), Ct);
        smtp.Connects.ShouldBe(3);
    }

    [Fact]
    public async Task NOT_U_026_Webhook_signature_format_and_verification_sample()
    {
        var secret = "whsec_test"u8.ToArray();
        var at = DateTimeOffset.FromUnixTimeSeconds(1_766_000_000);
        const string body = """{"kind":"alarm.raised"}""";
        var expected = Convert.ToHexString(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes("1766000000." + body))).ToLowerInvariant();

        var header = WebhookSignature.Sign(secret, body, at);
        header.ShouldBe("t=1766000000,v1=" + expected);
        WebhookSignature.Verify(secret, body, header, at.AddMinutes(1), TimeSpan.FromMinutes(5)).ShouldBeTrue();
        WebhookSignature.Verify(secret, body + " ", header, at, TimeSpan.FromMinutes(5)).ShouldBeFalse();
        WebhookSignature.Verify("other"u8, body, header, at, TimeSpan.FromMinutes(5)).ShouldBeFalse();
        WebhookSignature.Verify(secret, body, header, at.AddMinutes(10), TimeSpan.FromMinutes(5)).ShouldBeFalse();
        WebhookSignature.Verify(secret, body, "garbage", at, TimeSpan.FromMinutes(5)).ShouldBeFalse();

        var id = _h.Vault.Add("whsec_test");
        using var handler = new RecordingHandler(_ => RecordingHandler.Status(HttpStatusCode.OK));
        using var channel = new WebhookChannel(new StoredChannel(Guid.NewGuid(), new ChannelDocument("hook", ChannelKind.Webhook,
            Webhook: new WebhookSettings("https://hooks.example.com/a", Headers: new Dictionary<string, string> { ["X-Api-Key"] = "k" }, SigningSecret: id)), 1),
            new HttpClient(handler), _h.Vault, _h.Clock);
        await channel.SendAsync(Message(text: null, body: body), Ct);

        var (request, sent) = handler.Requests.Single();
        sent.ShouldBe(body);
        request.Method.ShouldBe(HttpMethod.Post);
        request.Content!.Headers.ContentType!.MediaType.ShouldBe("application/json");
        request.Headers.GetValues("X-Api-Key").Single().ShouldBe("k");
        request.Headers.GetValues(WebhookChannel.MessageIdHeader).Single().ShouldBe("01940000-0000-7000-8000-000000000001");
        WebhookSignature.Verify(secret, body, request.Headers.GetValues(WebhookSignature.Header).Single(), _h.Clock.GetUtcNow(), TimeSpan.FromMinutes(5)).ShouldBeTrue();
    }

    [Fact]
    public async Task NOT_U_027_Webhook_status_classification()
    {
        async Task<DeliveryResult> Send(Func<HttpRequestMessage, HttpResponseMessage> respond, WebhookSettings? settings = null)
        {
            using var handler = new RecordingHandler(respond);
            using var channel = new WebhookChannel(new StoredChannel(Guid.NewGuid(), new ChannelDocument("hook", ChannelKind.Webhook,
                Webhook: settings ?? new WebhookSettings("https://hooks.example.com/a")), 1), new HttpClient(handler), _h.Vault, _h.Clock);
            return await channel.SendAsync(Message(text: null, body: "{}"), Ct);
        }

        (await Send(_ => RecordingHandler.Status(HttpStatusCode.OK))).Outcome.ShouldBe(DeliveryOutcome.Sent);
        (await Send(_ => RecordingHandler.Status(HttpStatusCode.Accepted))).Outcome.ShouldBe(DeliveryOutcome.Sent);
        (await Send(_ => RecordingHandler.Status(HttpStatusCode.ServiceUnavailable))).ShouldBe(DeliveryResult.Transient("http 503"));
        (await Send(_ => RecordingHandler.Status(HttpStatusCode.TooManyRequests))).Outcome.ShouldBe(DeliveryOutcome.Transient);
        (await Send(_ => RecordingHandler.Status(HttpStatusCode.NotFound))).ShouldBe(DeliveryResult.Permanent("http 404"));
        (await Send(_ => RecordingHandler.Status(HttpStatusCode.Unauthorized))).Outcome.ShouldBe(DeliveryOutcome.Permanent);
        (await Send(_ => throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused"))).ShouldBe(DeliveryResult.Transient("no connection: ConnectionError: Connection refused"));
        (await Send(_ => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "The SSL connection could not be established, see inner exception.")))
            .ShouldBe(DeliveryResult.Transient("no connection: SecureConnectionError: The SSL connection could not be established, see inner exception."));
        (await Send(_ => throw new TaskCanceledException("timeout"))).ShouldBe(DeliveryResult.Transient("timeout"));
        (await Send(_ => RecordingHandler.Status(HttpStatusCode.OK), new WebhookSettings("http://hooks.example.com/a"))).Outcome.ShouldBe(DeliveryOutcome.Permanent);
        (await Send(_ => RecordingHandler.Status(HttpStatusCode.OK), new WebhookSettings("http://hooks.example.com/a", AllowHttp: true))).Outcome.ShouldBe(DeliveryOutcome.Sent);
    }

    [Fact]
    public void NOT_U_028_Teams_and_slack_presets_render_valid_json()
    {
        var model = JsonOf(AlarmModelJson("Door \"A\" forced \\ now"));
        foreach (var kind in NotificationKind.All)
        {
            foreach (var culture in new[] { "en", "fr", "ar" })
            {
                foreach (var preset in new[] { "teams", "slack" })
                {
                    var body = _h.Defaults.Preset(preset, kind, culture).ShouldNotBeNull();
                    var template = new NotificationTemplate("p", kind, ChannelKind.Webhook, culture, null, body, TemplateFormat.Json, 1);
                    var rendered = _h.Renderer.Render(template, model, new RenderTarget(culture, "UTC")).Body;
                    using var json = JsonDocument.Parse(rendered);
                    if (preset == "teams")
                    {
                        json.RootElement.GetProperty("attachments")[0].GetProperty("content").GetProperty("type").GetString().ShouldBe("AdaptiveCard");
                    }
                    else
                    {
                        json.RootElement.GetProperty("blocks").GetArrayLength().ShouldBe(kind.ForOutsiders ? 2 : 3); // Without a button.
                    }
                }

                using var generic = JsonDocument.Parse(_h.Renderer.Render(_h.Defaults.Find("default." + kind.Value, ChannelKind.Webhook, culture)!, model, new RenderTarget(culture, "UTC")).Body);
                generic.RootElement.GetProperty("kind").GetString().ShouldBe(kind.Value);
            }
        }

        _h.Defaults.Preset("generic", NotificationKind.AlarmRaised, "en").ShouldBeNull();
        using var teams = JsonDocument.Parse(_h.Renderer.Render(new NotificationTemplate("p", NotificationKind.AlarmRaised, ChannelKind.Webhook, "en", null,
            _h.Defaults.Preset("teams", NotificationKind.AlarmRaised, "en")!, TemplateFormat.Json, 1), model, new RenderTarget("en", "UTC")).Body);
        teams.RootElement.GetProperty("attachments")[0].GetProperty("content").GetProperty("body")[0].GetProperty("text").GetString()
            .ShouldBe("[] Door \"A\" forced \\ now"); // priority label comes from the router; the raw title survives escaping
    }

    [Fact]
    public async Task NOT_U_029_Channel_instances_as_cfg_object_types_with_validation_and_secrets()
    {
        var validator = new ChannelValidator(_h.Vault);
        async Task<string[]> Problems(ChannelDocument document) => [.. (await validator.ValidateAsync(document, Ct)).Select(p => p.Path + ":" + p.Reason)];

        (await Problems(new ChannelDocument("email-default", ChannelKind.Email, Email: new EmailSettings("smtp.example.com", "wp@example.com")))).ShouldBeEmpty();
        (await Problems(new ChannelDocument("Bad Id", ChannelKind.Email, Email: new EmailSettings("", "nope", Port: 0)))).ShouldBe(
            ["/instanceId:instance_id", "/email/host:missing", "/email/port:out_of_range", "/email/from:address"]);
        (await Problems(new ChannelDocument("mail", ChannelKind.Email, Email: new EmailSettings("h", "a@b.c", Security: SmtpSecurity.None)))).ShouldBe(["/email/security:insecure_not_allowed"]);
        (await Problems(new ChannelDocument("mail", ChannelKind.Email, Email: new EmailSettings("h", "a@b.c", Authentication: SmtpAuthentication.Password, Password: SecretId.New()))))
            .ShouldBe(["/email/password:secret_not_found"]);
        (await Problems(new ChannelDocument("mail", ChannelKind.Email, Email: new EmailSettings("h", "a@b.c", Authentication: SmtpAuthentication.Password,
            Password: _h.Vault.Add("pw"))))).ShouldBeEmpty();
        (await Problems(new ChannelDocument("mail", ChannelKind.Email, Email: new EmailSettings("h", "a@b.c", Authentication: SmtpAuthentication.OAuth2,
            OAuth: new OAuthSettings("generic", ""))))).ShouldBe(["/email/oAuth/clientId:missing", "/email/oAuth/tokenEndpoint:missing", "/email/oAuth/clientSecret:missing"]);
        (await Problems(new ChannelDocument("mail", ChannelKind.Email, Email: new EmailSettings("h", "a@b.c", Tls: new TlsSettings("pin", PinSha256: "zz"))))).ShouldBe(["/email/tls/pinSha256:pin"]);
        (await Problems(new ChannelDocument("hook", ChannelKind.Webhook, Webhook: new WebhookSettings("http://x.example/h", Preset: "irc", TimeoutSeconds: 0)))).ShouldBe(
            ["/webhook/url:insecure_not_allowed", "/webhook/preset:unsupported", "/webhook/timeoutSeconds:out_of_range"]);
        (await Problems(new ChannelDocument("hook", ChannelKind.Webhook, Webhook: new WebhookSettings("https://x.example/h", BodyTemplate: "{{#open}}")))).ShouldBe(["/webhook/bodyTemplate:template"]);
        (await Problems(new ChannelDocument("sms-1", ChannelKind.Sms))).ShouldBe(["/sms:missing"]);
        (await Problems(new ChannelDocument("push-1", ChannelKind.Push))).ShouldBe(["/kind:unsupported"]);
        (await Problems(new ChannelDocument("hook", ChannelKind.Webhook))).ShouldBe(["/webhook:missing"]);

        // As the CFG object type: problems, unique instance ids, permissions; published through the applier into the store.
        await _h.AddChannelsAsync();
        var type = new ChannelObjectType(_h.Config, validator);
        type.Type.ShouldBe("notifications.channel");
        type.PermissionFor(ConfigAccess.Edit).Value.ShouldBe("config.notifications.edit");
        type.PermissionFor(ConfigAccess.View).Value.ShouldBe("config.notifications.view");
        var duplicate = NotificationsJson.ToElement(new ChannelDocument("email-default", ChannelKind.Email, Email: new EmailSettings("h", "a@b.c")));
        var problems = await type.ValidateAsync(new DraftEntry(Guid.NewGuid(), new ConfigObjectRef(type.Type, Guid.NewGuid()), EntryOperation.Create, null, duplicate, _h.Clock.GetUtcNow()), null!, Ct);
        problems.Single().Code.ShouldBe(NotificationErrors.ChannelInvalid);
        problems.Single().Path.ShouldBe("/instanceId");
        (await type.ListAsync(new ConfigListQuery(), Ct).ToListAsync(Ct)).Count.ShouldBe(2);

        var id = Guid.NewGuid();
        var created = NotificationsJson.ToElement(new ChannelDocument("email-backup", ChannelKind.Email, Email: new EmailSettings("backup.example.com", "wp@example.com")));
        await using (var db = await _h.Factory.CreateDbContextAsync(Ct))
        {
            await type.WriteAsync(db, new DraftEntry(Guid.NewGuid(), new ConfigObjectRef(type.Type, id), EntryOperation.Create, null, created, _h.Clock.GetUtcNow()), Ct);
            await db.SaveChangesAsync(Ct);
        }

        (await _h.Config.LoadAsync(Ct)).Channels["email-backup"].Document.Email!.Host.ShouldBe("backup.example.com");
        (await type.LoadAsync(id, Ct))!.Ref.ShouldBe(new ConfigObjectRef("notifications.channel", id));
    }

    [Fact]
    public async Task NOT_U_040_Test_endpoint_per_channel()
    {
        await _h.AddChannelsAsync();
        var actor = UserId.New();

        (await _h.Admin.TestAsync("nope", "a@example.com", actor, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.ChannelNotFound);
        (await _h.Admin.TestAsync("email-default", "not-an-address", actor, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.AddressInvalid);
        var ok = (await _h.Admin.TestAsync("email-default", "a@example.com", actor, Ct)).Value;
        ok.ShouldBe(new ChannelTestResult(true, "250 OK a@example.com"));
        (await _h.Admin.TestAsync("ops-hook", "ignored", actor, Ct)).Value.Success.ShouldBeTrue();
        _h.Audit.Records.Select(r => r.Action.Value).ShouldBe(["notifications.channel.tested", "notifications.channel.tested"]);

        await _h.Config.SaveChannelAsync((await _h.Config.GetAsync(Ct)).Channels["ops-hook"].Id,
            new ChannelDocument("ops-hook", ChannelKind.Webhook, Enabled: false, Webhook: new WebhookSettings("https://hooks.example.com/x")), Ct);
        (await _h.Admin.TestAsync("ops-hook", "x", actor, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.ChannelUnavailable);

        // The real SMTP channel's test sends a test message.
        var smtp = new FakeSmtp();
        var result = await Smtp(new EmailSettings("smtp.example.com", "wp@example.com"), smtp).TestAsync("ops@example.com", Ct);
        result.Success.ShouldBeTrue();
        smtp.Sent.Single().Subject.ShouldBe("Watchpoint test message");
    }

    /// <summary>A recording SMTP server session.</summary>
    private sealed class FakeSmtp
    {
        public List<MimeMessage> Sent { get; } = [];

        public int Connects { get; private set; }

        public (string Host, int Port, SecureSocketOptions Options, bool Validation) LastConnect { get; private set; }

        public List<(string User, string Password)> Logins { get; } = [];

        public List<string> OAuthTokens { get; } = [];

        public Exception? FailNext { get; set; }

        public ISmtpSession Create() => new Session(this);

        private sealed class Session(FakeSmtp server) : ISmtpSession
        {
            public bool IsConnected { get; private set; }

            public Task ConnectAsync(string host, int port, SecureSocketOptions options, RemoteCertificateValidationCallback? validation, CancellationToken ct)
            {
                server.Connects++;
                server.LastConnect = (host, port, options, validation is not null);
                IsConnected = true;
                return Task.CompletedTask;
            }

            public Task AuthenticateAsync(string user, string password, CancellationToken ct)
            {
                server.Logins.Add((user, password));
                return Task.CompletedTask;
            }

            public Task AuthenticateOAuth2Async(string user, string accessToken, CancellationToken ct)
            {
                server.OAuthTokens.Add(accessToken);
                return Task.CompletedTask;
            }

            public Task<string> SendAsync(MimeMessage message, CancellationToken ct)
            {
                if (server.FailNext is { } failure)
                {
                    server.FailNext = null;
                    throw failure;
                }

                server.Sent.Add(message);
                return Task.FromResult("250 OK");
            }

            public Task DisconnectAsync(CancellationToken ct)
            {
                IsConnected = false;
                return Task.CompletedTask;
            }

            public void Dispose() => IsConnected = false;
        }
    }

    private sealed class FakeFiles : Dictionary<FileId, AttachmentContent>, IAttachmentSource
    {
        public Task<AttachmentContent?> ReadAsync(FileId file, CancellationToken ct) => Task.FromResult(TryGetValue(file, out var c) ? c : null);
    }
}
