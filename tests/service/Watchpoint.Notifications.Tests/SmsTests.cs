using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Contracts.Templates;
using Watchpoint.Notifications.Internal;
using Watchpoint.Notifications.Internal.Channels.Sms;
using Watchpoint.Notifications.Internal.Channels.Webhook;
using Watchpoint.Notifications.Internal.Configuration;
using Watchpoint.Notifications.Internal.Outbox;
using Watchpoint.Notifications.Internal.Rosters;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Notifications.Internal.Templates;
using Xunit;
using static Watchpoint.Notifications.Tests.NotificationsHarness;

namespace Watchpoint.Notifications.Tests;

/// <summary>SMS over HTTP: requests and answers of the providers, delivery reports, and what an SMS may say (spec NOT §9.1).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "U")]
[Trait("spec", "NOT")]
public sealed class SmsTests : IDisposable
{
    private const string Phone = "+212600000001";
    private const string Token = "auth-token";

    private static readonly Guid _message = Guid.Parse("01940000-0000-7000-8000-000000000001");

    private readonly NotificationsHarness _h = new();

    public void Dispose() => _h.Dispose();

    private async Task<(DeliveryResult Result, HttpRequestMessage Request, string Body)> SendAsync(SmsSettings settings, HttpStatusCode status = HttpStatusCode.OK, string answer = "{}", string text = "Door forced")
    {
        using var handler = new RecordingHandler(_ => RecordingHandler.Status(status, answer));
        using var channel = new SmsChannel(new StoredChannel(Guid.NewGuid(), new ChannelDocument("sms-1", ChannelKind.Sms, Sms: settings), 1), new HttpClient(handler), _h.Vault);
        var result = await channel.SendAsync(new ChannelMessage(_message, Phone, "Guard", null, text, null, "en", NotificationPriority.Critical), Ct);
        var (request, body) = handler.Requests.SingleOrDefault();
        return (result, request, body);
    }

    private static string Basic(string pair) => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(pair));

    [Fact]
    public async Task NOT_U_041_A_generic_gateway_is_a_matter_of_settings()
    {
        var json = new SmsSettings("generic", From: "Site", Secret: _h.Vault.Add("s\"1"), Url: "https://sms.example.com/send", BodyTemplate: """{"to":"{{to}}","msg":"{{ text }}","key":"{{secret}}","ref":"{{id}}","from":"{{from}}"}""",
            Headers: new Dictionary<string, string> { ["X-Tenant"] = "7" }, SuccessPath: "data.0.state", SuccessValues: ["queued", "OK"], IdPath: "data.0.id");
        var (result, request, body) = await SendAsync(json, answer: """{"data":[{"state":"ok","id":77}]}""", text: "He said \"{{secret}}\"\nنار");
        result.ShouldBe(new DeliveryResult(DeliveryOutcome.Sent, "77", null));
        (request.Method, request.RequestUri!.ToString(), request.Headers.GetValues("X-Tenant").Single()).ShouldBe((HttpMethod.Post, "https://sms.example.com/send", "7"));
        using (var sent = JsonDocument.Parse(body))
        {
            sent.RootElement.EnumerateObject().Select(p => p.Value.GetString()).ShouldBe([Phone, "He said \"{{secret}}\"\nنار", "s\"1", _message.ToString(), "Site"], "a value is never read as a placeholder");
        }

        // Taken only when the answer says so.
        (await SendAsync(json, answer: """{"data":[{"state":"rejected"}]}""")).Result.Outcome.ShouldBe(DeliveryOutcome.Transient);
        (await SendAsync(json, answer: "<html>")).Result.Outcome.ShouldBe(DeliveryOutcome.Transient);
        (await SendAsync(json, HttpStatusCode.TooManyRequests)).Result.Outcome.ShouldBe(DeliveryOutcome.Transient);
        (await SendAsync(json, HttpStatusCode.BadRequest, "no such number " + Phone)).Result.ShouldBe(DeliveryResult.Permanent("http 400"));

        // A form, with basic authentication.
        (_, request, body) = await SendAsync(new SmsSettings("generic", Username: "me", Secret: _h.Vault.Add("pw"), Url: "https://sms.example.com/f", Format: "form", BodyTemplate: "to={{toDigits}}&text={{text}}", Authentication: "basic"), text: "a&b=c é");
        request.Headers.Authorization!.ToString().ShouldBe(Basic("me:pw"));
        request.Content!.Headers.ContentType!.MediaType.ShouldBe("application/x-www-form-urlencoded");
        var form = HttpUtility.ParseQueryString(body);
        (form.Count, form["to"], form["text"]).ShouldBe((2, "212600000001", "a&b=c é"));

        // In the address, with a token in a header.
        (result, request, _) = await SendAsync(new SmsSettings("generic", Secret: _h.Vault.Add("tok"), Url: "https://sms.example.com/g?to={{to}}&t={{text}}", Method: "GET", Authentication: "header", AuthHeader: "X-Auth", AuthScheme: "Key"), text: "a&b");
        result.Outcome.ShouldBe(DeliveryOutcome.Sent);
        (request.Method, request.RequestUri!.AbsoluteUri, request.Headers.GetValues("X-Auth").Single(), request.Content).ShouldBe((HttpMethod.Get, "https://sms.example.com/g?to=%2B212600000001&t=a%26b", "Key tok", null));

        // Without TLS only when it is allowed; without its secret not at all.
        (await SendAsync(json with { Url = "http://sms.example.com" })).Result.Outcome.ShouldBe(DeliveryOutcome.Permanent);
        (await SendAsync(json with { Url = "http://sms.example.com", AllowHttp = true, SuccessPath = null })).Result.Outcome.ShouldBe(DeliveryOutcome.Sent);
        (result, request, _) = await SendAsync(json with { Secret = SecretId.New() });
        (result.Outcome, request).ShouldBe((DeliveryOutcome.Transient, null));
    }

    [Fact]
    public async Task NOT_U_042_Twilio_requests_answers_and_signatures()
    {
        var settings = new SmsSettings("twilio", From: "+15005550006", Account: "AC1", Secret: _h.Vault.Add(Token), CallbackUrl: "https://wp.example.com/");
        var (result, request, body) = await SendAsync(settings, HttpStatusCode.Created, """{"sid":"SM1","status":"queued","error_code":null}""");
        result.ShouldBe(new DeliveryResult(DeliveryOutcome.Sent, "SM1", null));
        request.RequestUri!.ToString().ShouldBe("https://api.twilio.com/2010-04-01/Accounts/AC1/Messages.json");
        request.Headers.Authorization!.ToString().ShouldBe(Basic("AC1:" + Token));
        var form = HttpUtility.ParseQueryString(body);
        (form["To"], form["From"], form["Body"]).ShouldBe((Phone, "+15005550006", "Door forced"));
        form["StatusCallback"].ShouldBe($"https://wp.example.com/api/v1/notifications/callbacks/twilio?instance=sms-1&message={_message}");

        // A messaging service, an API key, no reports.
        (_, request, body) = await SendAsync(settings with { From = "MG" + new string('a', 32), Username = "SK1", CallbackUrl = null });
        request.Headers.Authorization!.ToString().ShouldBe(Basic("SK1:" + Token));
        HttpUtility.ParseQueryString(body).AllKeys.ShouldBe(["To", "MessagingServiceSid", "Body"]);

        // Its words repeat the number: only the code is kept.
        (await SendAsync(settings, HttpStatusCode.BadRequest, $$"""{"code":21211,"message":"The number {{Phone}} is not valid"}""")).Result.ShouldBe(DeliveryResult.Permanent("twilio 21211"));
        (await SendAsync(settings, HttpStatusCode.TooManyRequests, """{"code":20429}""")).Result.ShouldBe(DeliveryResult.Transient("twilio 20429"));
        (await SendAsync(settings, HttpStatusCode.ServiceUnavailable, "down")).Result.ShouldBe(DeliveryResult.Transient("http 503"));

        // The example of the Twilio documentation and SDKs.
        const string Url = "https://mycompany.com/myapp.php?foo=1&bar=2";
        const string Call = "Digits=1234&CallSid=CA1234567890ABCDE&To=%2B18005551212&Caller=%2B14158675309&From=%2B14158675309";
        var twilio = SmsProviders.Find("twilio")!;
        SmsReport? Report(string url, string body, string? signature, string secret = "12345") => twilio.Report(url, _message, body, signature, Encoding.UTF8.GetBytes(secret), _h.Clock.GetUtcNow());
        Report(Url, Call, "RSOYDt4T1cUTdK1PDd93/VVr8B8=").ShouldBe(new SmsReport(_message, null, null));
        Report(Url + "3", Call, "RSOYDt4T1cUTdK1PDd93/VVr8B8=").ShouldBeNull();
        Report(Url, Call + "&MessageStatus=delivered", "RSOYDt4T1cUTdK1PDd93/VVr8B8=").ShouldBeNull();
        Report(Url, Call, "RSOYDt4T1cUTdK1PDd93/VVr8B8=", "other").ShouldBeNull();
        foreach (var garbage in new[] { null, "", "???", "AAAA", new string('A', 400) })
        {
            Report(Url, Call, garbage).ShouldBeNull();
        }

        foreach (var (status, delivered) in new (string, bool?)[] { ("queued", null), ("sent", null), ("delivered", true), ("undelivered", false), ("failed", false) })
        {
            var text = $"MessageStatus={status}&ErrorCode=30003";
            Report(Url, text, Signed(Url, text, "12345")).ShouldBe(new SmsReport(_message, delivered, "twilio 30003"));
        }
    }

    [Fact]
    public async Task NOT_U_043_Vonage_requests_answers_and_signatures()
    {
        var settings = new SmsSettings("vonage", From: "Watchpoint", Account: "key", Secret: _h.Vault.Add("sec"), SigningSecret: _h.Vault.Add(Token), CallbackUrl: "https://wp.example.com");
        var (result, request, body) = await SendAsync(settings, answer: """{"message-count":"2","messages":[{"status":"0","message-id":"V1"},{"status":"0","message-id":"V2"}]}""");
        result.ShouldBe(new DeliveryResult(DeliveryOutcome.Sent, "V1", null));
        request.RequestUri!.ToString().ShouldBe("https://rest.nexmo.com/sms/json");
        var form = HttpUtility.ParseQueryString(body);
        (form["api_key"], form["api_secret"], form["from"], form["to"], form["text"], form["client-ref"], form["type"], form["status-report-req"])
            .ShouldBe(("key", "sec", "Watchpoint", "212600000001", "Door forced", _message.ToString(), null, "1"));
        form["callback"]!.ShouldStartWith("https://wp.example.com/api/v1/notifications/callbacks/vonage?instance=sms-1&");
        HttpUtility.ParseQueryString((await SendAsync(settings, text: "إنذار")).Body)["type"].ShouldBe("unicode");

        // 200 also when it refuses.
        async Task<DeliveryResult> Answer(string answer) => (await SendAsync(settings, answer: answer)).Result;
        (await Answer($$"""{"messages":[{"status":"3","error-text":"Invalid to {{Phone}}"}]}""")).ShouldBe(DeliveryResult.Permanent("vonage 3"));
        (await Answer("""{"messages":[{"status":"1"}]}""")).ShouldBe(DeliveryResult.Transient("vonage 1"));
        (await Answer("""{"messages":[{"status":"0"},{"status":"5"}]}""")).Outcome.ShouldBe(DeliveryOutcome.Transient);
        foreach (var unreadable in new[] { "{}", "[]", "ok", """{"messages":[]}""", """{"messages":[{}]}""" })
        {
            (await Answer(unreadable)).Outcome.ShouldBe(DeliveryOutcome.Transient);
        }

        // The id is read from what is signed, not from the address.
        var vonage = SmsProviders.Find("vonage")!;
        SmsReport? Report(string body) => vonage.Report("unused", Guid.NewGuid(), body, null, Encoding.UTF8.GetBytes(Token), _h.Clock.GetUtcNow());
        Report(VonageReport("delivered", _message)).ShouldBe(new SmsReport(_message, true, "vonage 0"));
        Report(VonageReport("failed", _message, code: "6", sha512: true)).ShouldBe(new SmsReport(_message, false, "vonage 6"));
        Report(VonageReport("accepted", _message)).ShouldBe(new SmsReport(_message, null, "vonage 0"));
        var json = JsonSerializer.Serialize(SmsProviders.Fields(VonageReport("expired", _message)));
        Report(json).ShouldBe(new SmsReport(_message, false, "vonage 0"));
        Report(VonageReport("delivered", _message).Replace("delivered", "failed", StringComparison.Ordinal)).ShouldBeNull();
        Report(VonageReport("delivered", _message, secret: "other")).ShouldBeNull();
        Report("status=delivered&client-ref=" + _message).ShouldBeNull();
        Report("status=delivered&sig=" + new string('0', 32)).ShouldBeNull("MD5 is not accepted");
        Report("{").ShouldBeNull();
    }

    [Fact]
    public async Task NOT_U_044_Settings_and_numbers_are_checked()
    {
        var validator = new ChannelValidator(_h.Vault);
        async Task<string[]> Problems(SmsSettings settings) => [.. (await validator.ValidateAsync(new ChannelDocument("sms-1", ChannelKind.Sms, Sms: settings), Ct)).Select(p => p.Path + ":" + p.Reason)];
        var secret = _h.Vault.Add("x");
        var good = new SmsSettings("generic", Url: "https://sms.example.com/send", BodyTemplate: """{"to":"{{to}}","text":"{{text}}"}""");

        (await Problems(good)).ShouldBeEmpty();
        (await Problems(good with { Url = "https://sms.example.com/?to={{to}}&text={{text}}", Method = "GET", BodyTemplate = null })).ShouldBeEmpty();
        (await Problems(new SmsSettings("twilio", "+1", "AC", Secret: secret, CallbackUrl: "https://wp.example.com"))).ShouldBeEmpty();
        (await Problems(new SmsSettings("vonage", "W", "k", Secret: secret))).ShouldBeEmpty();

        (await Problems(new SmsSettings("pigeon"))).ShouldBe(["/sms/provider:unsupported"]);
        (await Problems(new SmsSettings("twilio"))).ShouldBe(["/sms/from:missing", "/sms/account:missing", "/sms/secret:missing"]);
        (await Problems(new SmsSettings("vonage", "W", "k", Secret: SecretId.New(), CallbackUrl: "http://wp.example.com"))).ShouldBe(["/sms/callbackUrl:insecure_not_allowed", "/sms/signingSecret:missing", "/sms/secret:secret_not_found"]);
        (await Problems(good with { Url = "https://sms.example.com/?p={{secret}}", Secret = secret })).ShouldBe(["/sms/url:template"]);
        (await Problems(good with { Url = "https://{{to}}.example.com/" })).ShouldContain("/sms/url:template");
        (await Problems(good with { Url = "https://me:pw@sms.example.com/" })).ShouldBe(["/sms/url:url"]);
        (await Problems(good with { Url = null })).ShouldBe(["/sms/url:template", "/sms/url:url"]);
        foreach (var body in new[] { null, """{"to":"{{to}}"}""", """{"to":{{to}},"text":"{{text}}"}""", """{"to":"{{to}}","text":"{{text}}","x":"{{nope}}"}""" })
        {
            (await Problems(good with { BodyTemplate = body })).ShouldBe(["/sms/bodyTemplate:template"], body);
        }

        (await Problems(good with { Method = "DELETE", Format = "xml", Authentication = "digest", TimeoutSeconds = 0 }))
            .ShouldBe(["/sms/method:unsupported", "/sms/format:unsupported", "/sms/authentication:unsupported", "/sms/timeoutSeconds:out_of_range"]);
        (await Problems(good with { Authentication = "header", AuthHeader = "X Y" })).ShouldBe(["/sms/secret:missing", "/sms/authHeader:header"]);
        (await Problems(good with { Headers = new Dictionary<string, string> { ["authorization"] = "Bearer x" } })).ShouldBe(["/sms/headers:header"], "a password belongs into the vault");

        foreach (var (number, valid) in new[] { (Phone, true), ("+15550100", true), ("0600000001", false), ("+0123456789", false), ("+1", false), ("+1234567890123456", false), ("+21260000000a", false), (Phone + "\n", false) })
        {
            ChannelValidator.PhoneRegex().IsMatch(number).ShouldBe(valid, number);
        }
    }

    [Fact]
    public async Task NOT_U_108_A_message_reported_as_not_delivered_goes_on_like_a_failure()
    {
        // Critical: the other channel of the person; the same report again changes nothing.
        var (alarm, message) = await SentAsync(NotificationPriority.Critical);
        (await ReportAsync(message, "sent")).ShouldBeTrue();
        (await ReportAsync(message, "undelivered")).ShouldBeTrue();
        (await ReportAsync(message, "undelivered")).ShouldBeTrue();
        await _h.Worker.RunOnceAsync("email-default", Ct);
        _h.Delivered.Select(d => d.Instance).ShouldBe(["sms", "email-default"]);
        Timeline(alarm).ShouldBe([("sms", "sent", null), ("sms", "failed", "twilio 30003"), ("email", "sent", null)]);
        _h.Events.Kinds.ShouldBeEmpty();

        // Not critical: nobody was reached.
        _h.Clock.Advance(TimeSpan.FromMinutes(5));
        (alarm, message) = await SentAsync(NotificationPriority.High);
        (await ReportAsync(message, "failed")).ShouldBeTrue();
        Timeline(alarm).ShouldBe([("sms", "sent", null), ("sms", "failed", "twilio 30003"), ("", "nobodyReached", UnreachedReport.NotDelivered)]);

        // Delivered: said once, and a failure that comes after it is wrong.
        _h.Clock.Advance(TimeSpan.FromMinutes(5));
        (alarm, message) = await SentAsync(NotificationPriority.High);
        foreach (var status in new[] { "delivered", "delivered", "failed" })
        {
            (await ReportAsync(message, status)).ShouldBeTrue();
        }

        Timeline(alarm).ShouldBe([("sms", "sent", null), ("sms", "delivered", null)]);

        // A summary: every alarm it stands for.
        _h.Clock.Advance(TimeSpan.FromMinutes(5));
        List<AlarmId> alarms = [];
        for (var i = 0; i < 7; i++)
        {
            alarms.Add((await SentAsync(NotificationPriority.High)).Alarm);
        }

        _h.Clock.Advance(TimeSpan.FromMinutes(2));
        await _h.Worker.RunOnceAsync("sms", Ct);
        message = (await _h.MessagesAsync()).Single(m => m.Kind == NotificationKind.AlarmSummary.Value).Id;
        (await ReportAsync(message, "undelivered")).ShouldBeTrue();
        foreach (var waited in alarms[5..])
        {
            Timeline(waited).ShouldBe([("sms", "sent", null), ("sms", "failed", "twilio 30003"), ("", "nobodyReached", UnreachedReport.NotDelivered)]);
        }

        (await _h.MessagesAsync()).Count(m => alarms[5..].Any(a => a.Value == m.AlarmId) && m.Status == (short)MessageStatus.Failed).ShouldBe(2);
    }

    [Fact]
    public async Task NOT_U_109_A_report_can_be_faster_than_the_answer_and_needs_the_right_signature()
    {
        // The report comes while the request is still open: its outcome stays.
        _h.WhileSending = m => ReportAsync(m.MessageId, "undelivered");
        var (alarm, message) = await SentAsync(NotificationPriority.Critical);
        _h.WhileSending = null;
        (await _h.MessagesAsync()).Single(m => m.Id == message).Status.ShouldBe((short)MessageStatus.Failed);
        await _h.Worker.RunOnceAsync("email-default", Ct);
        Timeline(alarm).ShouldBe([("sms", "failed", "twilio 30003"), ("email", "sent", null)]);

        // Wrong: the token, the message in the address, the instance, the provider, an unknown message.
        (alarm, message) = await SentAsync(NotificationPriority.High);
        (await ReportAsync(message, "failed", token: "other")).ShouldBeFalse();
        var body = "MessageStatus=failed";
        var signature = Signed(Address("sms", Guid.NewGuid()), body, Token);
        (await _h.Reports.TakeAsync("twilio", "sms", message, body, signature, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.CallbackInvalidSignature);
        foreach (var (provider, instance) in new[] { ("twilio", "nope"), ("twilio", (string?)null), ("vonage", "sms"), ("webhook", "sms"), ("generic", "sms"), ("a\nb", "sms") })
        {
            (await _h.Reports.TakeAsync(provider, instance, message, body, signature, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.CallbackInvalidSignature);
        }

        (await ReportAsync(Guid.NewGuid(), "failed")).ShouldBeFalse();
        await _h.Config.SaveChannelAsync(Guid.CreateVersion7(), new ChannelDocument("sms-2", ChannelKind.Sms, Sms: new SmsSettings("twilio", "+1", "AC1", Secret: _h.Vault.Add("two"), CallbackUrl: "https://wp.example.com")), Ct);
        (await _h.Reports.TakeAsync("twilio", "sms-2", message, body, Signed(Address("sms-2", message), body, "two"), Ct)).IsSuccess.ShouldBeFalse("the message of another channel");
        Timeline(alarm).ShouldBe([("sms", "sent", null)]);

        // A generic gateway reports like a webhook receiver.
        await _h.Config.SaveChannelAsync(_sms, new ChannelDocument("sms", ChannelKind.Sms, Sms: new SmsSettings("generic", SigningSecret: _h.Vault.Add(Token), CallbackUrl: "https://wp.example.com")), Ct);
        body = $$"""{"messageId":"{{message}}","status":"failed","error":"{{Phone}}"}""";
        (await _h.Reports.TakeAsync("generic", "sms", Guid.Empty, body, WebhookSignature.Sign(Encoding.UTF8.GetBytes(Token), body, _h.Clock.GetUtcNow()), Ct)).IsSuccess.ShouldBeTrue();
        Timeline(alarm)[1].ShouldBe(("sms", "failed", "not delivered"), "not the provider's words");
    }

    [Fact]
    public async Task NOT_U_129_A_provider_that_hangs_up_during_its_report_does_not_stop_the_other_channel()
    {
        var (alarm, message) = await SentAsync(NotificationPriority.Critical);
        using var request = new CancellationTokenSource();
        _h.Log.Meanwhile = request.CancelAsync;

        (await ReportAsync(message, "undelivered", ct: request.Token)).ShouldBeTrue();

        // The same report again changes nothing, so what the first one began is all there is.
        request.IsCancellationRequested.ShouldBeTrue();
        _h.Log.Meanwhile = null;
        (await ReportAsync(message, "undelivered")).ShouldBeTrue();
        await _h.Worker.RunOnceAsync("email-default", Ct);
        Timeline(alarm).ShouldBe([("sms", "sent", null), ("sms", "failed", "twilio 30003"), ("email", "sent", null)]);
    }

    [Fact]
    public async Task NOT_U_110_A_late_report_still_calls_the_next_of_a_roster()
    {
        await ChannelsAsync();
        async Task<RecipientDocument> ContactAsync(string name, string? phone)
        {
            var id = ContactId.New();
            await _h.Config.SaveContactAsync(id, new ContactDocument(name, phone is null ? name + "@example.com" : null, phone, "en", null, [phone is null ? ChannelKind.Email : ChannelKind.Sms], null), null, Ct);
            return new(Contact: id.Value);
        }

        var roster = RosterId.New();
        await _h.Config.SaveRosterAsync(roster, new RosterDocument("Guards", null, [new RosterEntryDocument(1, null, null, null, null, [await ContactAsync("ada", Phone)])], [await ContactAsync("eve", null)]), 0, null, Ct);
        async Task<Guid> CallAsync()
        {
            await _h.Router.SendAsync(Request(NotificationKind.AlarmRaised, [new RecipientRef.Roster(roster)], NotificationPriority.High, AlarmModelJson(),
                context: new NotificationContext(Guid.CreateVersion7(), new NotificationIssuer("Alarms"), AlarmId.New())), Ct);
            await _h.Worker.RunOnceAsync("sms", Ct);
            return (await _h.MessagesAsync()).OrderBy(m => m.CreatedAt).Last(m => m.Channel == (short)ChannelKind.Sms).Id;
        }

        async Task PassAsync(TimeSpan time)
        {
            _h.Clock.Advance(time);
            await _h.Calls.RunOnceAsync(Ct);
        }

        var message = await CallAsync();
        await PassAsync(TimeSpan.FromMinutes(2));
        await PassAsync(TimeSpan.FromHours(1));
        (await _h.CallsAsync()).ShouldHaveSingleItem();
        (await ReportAsync(message, "undelivered")).ShouldBeTrue();
        await PassAsync(TimeSpan.FromMinutes(6));
        await _h.Worker.RunOnceAsync("email-default", Ct);
        _h.Delivered.Select(d => d.Message.Address).ShouldBe([Phone, "eve@example.com"]);
        (await _h.CallsAsync()).ShouldBeEmpty();

        // Delivered, or no report at all for hours: the call goes.
        message = await CallAsync();
        await PassAsync(TimeSpan.FromMinutes(2));
        (await ReportAsync(message, "delivered")).ShouldBeTrue();
        await PassAsync(TimeSpan.FromMinutes(2));
        (await _h.CallsAsync()).ShouldBeEmpty();
        await CallAsync();
        await PassAsync(TimeSpan.FromMinutes(2));
        await PassAsync(OutboxStore.ReportsFor);
        (await _h.CallsAsync()).ShouldBeEmpty();
        _h.Delivered.Count.ShouldBe(4);
    }

    [Fact]
    public async Task NOT_U_111_An_SMS_template_has_no_personal_field()
    {
        NotificationTemplate Sms(string body, NotificationKind? kind = null, ChannelKind channel = ChannelKind.Sms) => new("default." + (kind ?? NotificationKind.AlarmRaised).Value, kind ?? NotificationKind.AlarmRaised, channel, "en", null, body, TemplateFormat.Text, 1);
        string[] Reasons(NotificationTemplate template) => [.. _h.Renderer.Validate(template).Select(p => p.Placeholder + ":" + p.Reason)];

        foreach (var body in new[] { "{{alarm.owner}}", "{{alarm.report | truncate:5}}", "{{#alarm}}{{owner}}{{/alarm}}", "{{#alarm.owner}}taken{{/alarm.owner}}", "{{#source}}{{alarm.owner}}{{/source}}", "{{recipient.name}}", "{{alarm}}", "{{#recipient}}{{.}}{{/recipient}}" })
        {
            Reasons(Sms(body)).ShouldContain(r => r.EndsWith(":personal", StringComparison.Ordinal), body);
            Reasons(Sms(body, channel: ChannelKind.Email)).ShouldNotContain(r => r.EndsWith(":personal", StringComparison.Ordinal));
        }

        Reasons(Sms("{{maintenance.startedBy}} {{maintenance.scope}}", NotificationKind.MaintenanceStarted)).ShouldBe(["maintenance.startedBy:personal"]);
        Reasons(Sms("{{alarm.owner}}", new NotificationKind("site.own"))).ShouldBe(["alarm.owner:personal"], "also for a kind without a model");
        foreach (var shipped in _h.Defaults.All.Where(t => t.Channel == ChannelKind.Sms))
        {
            Reasons(shipped).ShouldBeEmpty(shipped.Key);
        }

        // One of before the rule: the shipped text is sent instead.
        await ChannelsAsync();
        var id = Guid.CreateVersion7();
        await _h.Config.SaveTemplateAsync(id, Sms("Taken by {{alarm.owner}}"), Ct);
        await SentAsync(NotificationPriority.High);
        _h.Delivered[^1].Message.Body.ShouldStartWith("[Critical] Door forced - Door 1 - ");
        await _h.Config.SaveTemplateAsync(id, Sms("Own text: {{alarm.title}}"), Ct);
        await SentAsync(NotificationPriority.High);
        _h.Delivered[^1].Message.Body.ShouldBe("Own text: Door forced");
    }

    [Theory]
    [InlineData("en", "Critical alarm. Open Watchpoint: ")]
    [InlineData("fr", "Alarme (Critique). Ouvrez Watchpoint: ")]
    [InlineData("ar", "إنذار (حرجة). افتح Watchpoint: ")]
    public async Task NOT_U_112_A_short_channel_says_only_that_there_is_an_alarm(string culture, string begins)
    {
        await ChannelsAsync(isShort: true);
        var snapshot = await _h.Config.GetAsync(Ct);
        string Render(NotificationKind kind, string model) => _h.Messages.Render(Request(kind, [], model: model), new Internal.Routing.ResolvedRecipient("c", "contact", null, "Ada", null, false, Phone, true, null, culture, "UTC", [ChannelKind.Sms], null, null),
            ChannelKind.Sms, snapshot.Channels["sms"], snapshot)!.Body;

        var model = AlarmModelJson();
        foreach (var kind in _h.Schemas.Kinds.Select(k => new NotificationKind(k)).Where(k => k != NotificationKind.ContactVerification))
        {
            var text = Render(kind, kind == NotificationKind.AlarmSummary ? """{"summary":{"count":7,"bands":[{"band":"critical","count":7}],"alarms":[{"title":"Door forced"}],"location":"HQ"}}""" : model);
            if (kind.ForOutsiders)
            {
                text.ShouldNotContain("wp.example.com"); // They may have no account.
            }
            else
            {
                text.ShouldEndWith("Watchpoint: https://wp.example.com/");
            }

            foreach (var secret in new[] { "Door", "HQ", "Ada", "Main site", "{{" })
            {
                text.ShouldNotContain(secret);
            }
        }

        Render(NotificationKind.AlarmRaised, model).ShouldStartWith(begins);
        Render(NotificationKind.AlarmSummary, """{"summary":{"count":7,"bands":[]}}""").ShouldContain("7");
        Render(NotificationKind.ContactVerification, """{"verification":{"code":"123456","expiresInMinutes":15}}""").ShouldContain("123456");
    }

    [Fact]
    public void NOT_U_113_A_long_text_is_cut_to_six_parts()
    {
        SmsText.Fit("Door forced").ShouldBe("Door forced");
        var latin = SmsText.Fit(new string('a', 2000));
        (latin.Length, latin[^4..]).ShouldBe((6 * 153, "a..."));
        SmsText.Fit(new string('a', 6 * 153)).ShouldNotEndWith("...");
        SmsText.Fit(new string('ن', 2000)).Length.ShouldBe(6 * 67);
        var emoji = SmsText.Fit(string.Concat(Enumerable.Repeat("🔥", 500)));
        SmsSegments.Of(emoji).Segments.ShouldBe(6);
        char.IsLowSurrogate(emoji[^4]).ShouldBeTrue("never half of a character");
    }

    [Fact]
    public async Task NOT_U_114_The_secrets_of_a_channel_go_to_the_vault()
    {
        var secrets = new ChannelSecrets(_h.Vault);
        var id = Guid.NewGuid();
        var before = _h.Vault.Secrets.Count;
        async Task<(ChannelDocument? Document, SecretId[] Created)> Store(ChannelDocument document, params (string Path, string Value)[] values)
        {
            List<SecretId> created = [];
            var result = await secrets.StoreAsync(id, document, values.ToDictionary(v => v.Path, v => v.Value), created, Ct);
            return (result.TryGetValue(out var stored, out _) ? stored : null, [.. created]);
        }

        var sms = new ChannelDocument("sms-1", ChannelKind.Sms, Sms: new SmsSettings("vonage"));
        var (stored, created) = await Store(sms, ("/sms/secret", "a"), ("/sms/signingSecret", "b"));
        ChannelSecrets.Of(stored).ShouldBe(created);
        created.Select(c => Encoding.UTF8.GetString(_h.Vault.Secrets[c])).ShouldBe(["a", "b"]);
        NotificationsJson.Serialize(stored!).ShouldNotContain("\"a\"");

        var email = new ChannelDocument("m", ChannelKind.Email, Email: new EmailSettings("h", "f", OAuth: new OAuthSettings("https://id.example.com", "c")));
        (stored, created) = await Store(email, ("/email/password", "p"), ("/email/oAuth/clientSecret", "c"), ("/email/oAuth/refreshToken", "r"));
        ChannelSecrets.Of(stored).ShouldBe(created);
        (stored, created) = await Store(new ChannelDocument("w", ChannelKind.Webhook, Webhook: new WebhookSettings("https://x")), ("/webhook/signingSecret", "s"));
        stored!.Webhook!.SigningSecret.ShouldBe(created.ShouldHaveSingleItem());
        _h.Vault.Secrets.Count.ShouldBe(before + 6);

        // No such field, no such settings, nothing in it: the caller gets what to delete.
        foreach (var (path, value) in new[] { ("/sms/url", "x"), ("/webhook/signingSecret", "x"), ("/sms/secret", ""), ("/sms/secret", new string('x', 5000)) })
        {
            (stored, created) = await Store(sms, ("/sms/signingSecret", "b"), (path, value));
            stored.ShouldBeNull();
            await secrets.DeleteAsync(id, created, Ct);
        }

        _h.Vault.Secrets.Count.ShouldBe(before + 6);
        (await new ChannelSecrets(null).StoreAsync(id, sms, new Dictionary<string, string> { ["/sms/secret"] = "a" }, [], Ct)).IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task NOT_U_115_A_stored_secret_goes_only_to_the_address_it_was_entered_for()
    {
        SecretId a = _h.Vault.Add("a"), b = _h.Vault.Add("b");
        static ChannelDocument Mail(EmailSettings e) => new("c", ChannelKind.Email, Email: e);
        static ChannelDocument Hook(WebhookSettings w) => new("c", ChannelKind.Webhook, Webhook: w);
        static ChannelDocument Sms(SmsSettings s) => new("c", ChannelKind.Sms, Sms: s);
        static IEnumerable<string> Again(ChannelDocument? before, ChannelDocument after, params SecretId[] entered) => ChannelSecrets.AskAgain(before, after, entered).Select(p => p.Path + ":" + p.Reason);

        var mail = new EmailSettings("smtp.example.com", "wp@example.com", Authentication: SmtpAuthentication.Password, Username: "u", Password: a);
        foreach (var moved in new[] { mail with { Host = "other.example.com" }, mail with { Port = 25 }, mail with { Security = SmtpSecurity.None }, mail with { AllowInsecure = true } })
        {
            Again(Mail(mail), Mail(moved)).ShouldBe(["/email/password:enter_again"]);
            Again(Mail(mail), Mail(moved with { Password = b }), b).ShouldBeEmpty("entered again");
            Again(Mail(mail), Mail(moved with { Password = null })).ShouldBeEmpty("nothing is sent");
        }

        Again(Mail(mail), Mail(mail with { Host = "SMTP.example.com", From = "x@example.com", Username = "v" })).ShouldBeEmpty("the same address");

        // The token goes to the mail server, so both addresses count.
        var token = mail with { Password = null, Authentication = SmtpAuthentication.OAuth2, OAuth = new OAuthSettings("generic", "c", TokenEndpoint: "https://id.example.com/t", ClientSecret: a, RefreshToken: b) };
        foreach (var moved in new[] { token with { Host = "other.example.com" }, token with { OAuth = token.OAuth! with { TokenEndpoint = "https://id.example.com:8443/t" } }, token with { OAuth = token.OAuth! with { Provider = "google", TokenEndpoint = null } } })
        {
            Again(Mail(token), Mail(moved)).ShouldBe(["/email/oAuth/clientSecret:enter_again", "/email/oAuth/refreshToken:enter_again"]);
        }

        Again(Mail(token), Mail(token with { OAuth = token.OAuth! with { TokenEndpoint = "https://id.example.com/other", Scope = "s" } })).ShouldBeEmpty();

        var hook = new WebhookSettings("https://hooks.example.com/a", SigningSecret: a);
        foreach (var moved in new[] { hook with { Url = "https://other.example.com/a" }, hook with { Url = "https://hooks.example.com:444/a" }, hook with { Url = "http://hooks.example.com/a" }, hook with { AllowHttp = true } })
        {
            Again(Hook(hook), Hook(moved)).ShouldBe(["/webhook/signingSecret:enter_again"]);
        }

        Again(Hook(hook), Hook(hook with { Url = "https://hooks.example.com/b" })).ShouldBeEmpty();

        var sms = new SmsSettings("generic", Secret: a, SigningSecret: b, Url: "https://sms.example.com/{{to}}");
        foreach (var moved in new[] { sms with { Url = "https://other.example.com/{{to}}" }, sms with { AllowHttp = true }, sms with { Provider = "twilio", Url = null } })
        {
            Again(Sms(sms), Sms(moved)).ShouldBe(["/sms/secret:enter_again", "/sms/signingSecret:enter_again"]);
        }

        Again(Sms(sms), Sms(sms with { Url = "https://sms.example.com/v2/{{to}}", Short = true })).ShouldBeEmpty();
        Again(null, Sms(sms), a).ShouldBe(["/sms/signingSecret:enter_again"], "a new channel has no stored secret");
        Again(Sms(sms), Sms(sms with { Secret = b })).ShouldBe(["/sms/secret:enter_again"], "nor the one of another field");

        // The same for a draft, which cannot bring a secret.
        await ChannelsAsync();
        var stored = (await _h.Config.GetAsync(Ct)).Channels["sms"].Document;
        var type = new ChannelObjectType(_h.Config, new ChannelValidator(_h.Vault));
        async Task<string?[]> Draft(ChannelDocument document) => [.. (await type.ValidateAsync(new DraftEntry(Guid.NewGuid(), new ConfigObjectRef(type.Type, _sms), EntryOperation.Update, 1,
            NotificationsJson.ToElement(document), _h.Clock.GetUtcNow()), null!, Ct)).Select(p => p.Path)];
        (await Draft(stored with { Enabled = false })).ShouldBeEmpty();
        (await Draft(stored with { Sms = stored.Sms! with { Url = "https://other.example.com" } })).ShouldBe(["/sms/secret"]);
    }

    private readonly Guid _sms = Guid.CreateVersion7();

    private async Task ChannelsAsync(bool isShort = false)
    {
        await _h.Config.SaveChannelAsync(Guid.CreateVersion7(), new ChannelDocument("email-default", ChannelKind.Email, Email: new EmailSettings("smtp.example.com", "wp@example.com")), Ct);
        await _h.Config.SaveChannelAsync(_sms, new ChannelDocument("sms", ChannelKind.Sms, Sms: new SmsSettings("twilio", "+1", "AC1", Secret: _h.Vault.Add(Token), CallbackUrl: "https://wp.example.com", Short: isShort)), Ct);
    }

    /// <summary>An alarm message to somebody who has a phone and an e-mail address, sent by SMS.</summary>
    private async Task<(AlarmId Alarm, Guid Message)> SentAsync(NotificationPriority priority)
    {
        if ((await _h.Config.GetAsync(Ct)).Channels.Count == 0)
        {
            await ChannelsAsync();
        }

        var contact = ContactId.New();
        await _h.Config.SaveContactAsync(contact, new ContactDocument("Ada", "ada@example.com", Phone, "en", "UTC", [ChannelKind.Sms], null), null, Ct);
        var alarm = AlarmId.New();
        await _h.Router.SendAsync(Request(NotificationKind.AlarmRaised, [new RecipientRef.Contact(contact)], priority, AlarmModelJson(),
            context: new NotificationContext(Guid.CreateVersion7(), new NotificationIssuer("Alarms"), alarm)), Ct);
        await _h.Worker.RunOnceAsync("sms", Ct);
        return (alarm, (await _h.MessagesAsync()).Single(m => m.AlarmId == alarm.Value && m.Channel == (short)ChannelKind.Sms).Id);
    }

    private async Task<bool> ReportAsync(Guid message, string status, string token = Token, CancellationToken? ct = null)
    {
        var body = $"MessageStatus={status}&ErrorCode=30003";
        return (await _h.Reports.TakeAsync("twilio", "sms", message, body, Signed(Address("sms", message), body, token), ct ?? Ct)).IsSuccess;
    }

    private static string Address(string instance, Guid message) => $"https://wp.example.com/api/v1/notifications/callbacks/twilio?instance={instance}&message={message}";

    /// <summary>A Twilio signature, computed as its documentation says.</summary>
    [SuppressMessage("Security", "CA5350:Do Not Use Weak Cryptographic Algorithms", Justification = "The algorithm of the provider")]
    private static string Signed(string url, string body, string token)
    {
        var form = HttpUtility.ParseQueryString(body);
        return Convert.ToBase64String(HMACSHA1.HashData(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(url + string.Concat(form.AllKeys.Order(StringComparer.Ordinal).Select(k => k + form[k])))));
    }

    private static string VonageReport(string status, Guid message, string code = "0", string secret = Token, bool sha512 = false)
    {
        (string Name, string Value)[] fields = [("msisdn", "212600000001"), ("status", status), ("err-code", code), ("client-ref", message.ToString()), ("note", "a&b=c"), ("timestamp", "1797498000")];
        var text = Encoding.UTF8.GetBytes(string.Concat(fields.OrderBy(f => f.Name, StringComparer.Ordinal).Select(f => $"&{f.Name}={f.Value.Replace('&', '_').Replace('=', '_')}")));
        var key = Encoding.UTF8.GetBytes(secret);
        var signature = Convert.ToHexString(sha512 ? HMACSHA512.HashData(key, text) : HMACSHA256.HashData(key, text));
        return string.Join('&', fields.Append(("sig", signature)).Select(f => f.Item1 + "=" + Uri.EscapeDataString(f.Item2)));
    }

    private List<(string Channel, string Status, string? Why)> Timeline(AlarmId alarm) => [.. _h.Log.Records
        .Select(r => _h.LogRegistry.DeserializeBody<AlarmNotificationStatusBody>(r.Envelope.Kind, r.Envelope.Body)).Where(b => b.AlarmId == alarm.Value).Select(b => (b.Channel, b.Status, b.Error))];
}
