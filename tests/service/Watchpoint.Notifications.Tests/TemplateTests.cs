using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Shouldly;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Templates;
using Watchpoint.Notifications.Internal.Adapters;
using Watchpoint.Notifications.Internal.Templates;
using Xunit;
using static Watchpoint.Notifications.Tests.NotificationsHarness;

namespace Watchpoint.Notifications.Tests;

/// <summary>Template engine, validation, defaults, SMS segments, preview (spec NOT §6).</summary>
[Trait("layer", "U")]
[Trait("spec", "NOT")]
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class TemplateTests : IDisposable
{
    private readonly NotificationsHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static NotificationTemplate Template(string body, TemplateFormat format = TemplateFormat.Text, string? subject = null, string kind = "alarm.raised") =>
        new("t", new NotificationKind(kind), ChannelKind.Email, "en", subject, body, format, 1);

    private RenderedTemplate Render(NotificationTemplate template, string model, string culture = "en", string zone = "UTC") =>
        _h.Renderer.Render(template, JsonOf(model), new RenderTarget(culture, zone));

    [Fact]
    public void NOT_U_010_Renderer_placeholders_sections_filters_and_escaping()
    {
        const string model = """
            {"alarm":{"title":"Door <forced> & \"open\"","raisedAt":"2026-12-17T08:30:00Z","procedure":[{"title":"Call guard"},{"title":"Check door"}],"report":""},
             "source":{"name":"Lobby door"},"reminder":{"openFor":3725}}
            """;
        Render(Template("{{alarm.title | upper}} / {{source.name | truncate:6}} / {{reminder.openFor | duration}}"), model).Body
            .ShouldBe("DOOR <FORCED> & \"OPEN\" / Lobby… / 1h 2m 5s");
        Render(Template("{{#alarm.procedure}}- {{title}}\n{{/alarm.procedure}}{{^alarm.report}}no report{{/alarm.report}}"), model).Body
            .ShouldBe("- Call guard\n- Check door\nno report");
        Render(Template("{{alarm.raisedAt | time}} | {{alarm.raisedAt | date}}"), model, "en-US", "Europe/Paris").Body.ShouldBe("12/17/2026 9:30 AM | 12/17/2026"); // no-break spaces normalised

        Render(Template("<b>{{alarm.title}}</b>", TemplateFormat.Html), model).Body.ShouldBe("<b>Door &lt;forced&gt; &amp; &quot;open&quot;</b>");
        var json = Render(Template("{\"t\":\"{{alarm.title}}\"}", TemplateFormat.Json), model).Body;
        JsonDocument.Parse(json).RootElement.GetProperty("t").GetString().ShouldBe("Door <forced> & \"open\"");

        var missing = Render(Template("[{{alarm.state}}]"), model);
        missing.Body.ShouldBe("[]");
        missing.MissingValues.ShouldBe(["alarm.state"]);
    }

    [Fact]
    public void NOT_U_011_Validation_reports_unknown_placeholders_with_line_numbers()
    {
        var problems = _h.Renderer.Validate(Template("Alarm {{alarm.title}}\n{{alarm.nope}}\n{{#alarm.procedure}}{{title}} {{bogus}}{{/alarm.procedure}}\n{{alarm.title | shout}}",
            subject: "{{source.name}}"));
        problems.ShouldContain(new TemplateProblem("alarm.nope", 2, "unknown"));
        problems.ShouldContain(new TemplateProblem("bogus", 3, "unknown"));
        problems.ShouldContain(p => p.Reason == "filter" && p.Line == 4);
        problems.ShouldNotContain(p => p.Placeholder == "title" || p.Placeholder == "source.name" || p.Placeholder == "alarm.title");
        _h.Renderer.Validate(Template("{{#alarm.procedure}}open")).ShouldContain(new TemplateProblem("alarm.procedure", 1, "unclosed"));
        _h.Renderer.Validate(Template("{{site.name}} {{link.web}} {{recipient.name}}")).ShouldBeEmpty();

        TemplateService.Invalid(problems)!.Code.Value.ShouldBe(NotificationErrors.TemplateInvalid);
    }

    [Fact]
    public void NOT_U_012_Default_templates_exist_for_every_kind_channel_culture_and_arabic_html_is_rtl()
    {
        foreach (var kind in NotificationKind.All)
        {
            foreach (var channel in new[] { ChannelKind.Email, ChannelKind.Sms, ChannelKind.Webhook, ChannelKind.Push })
            {
                foreach (var culture in new[] { "en", "fr", "ar" })
                {
                    var template = _h.Defaults.Find("default." + kind.Value, channel, culture);
                    template.ShouldNotBeNull($"{kind} {channel} {culture}");
                    _h.Renderer.Validate(template).ShouldBeEmpty($"{kind} {channel} {culture}");
                }
            }
        }

        _h.Defaults.Find("default.alarm.raised", ChannelKind.Email, "ar")!.Body.ShouldContain("dir=\"rtl\"");
        _h.Defaults.Find("default.alarm.raised", ChannelKind.Email, "fr")!.Body.ShouldContain("dir=\"ltr\"");
        _h.Defaults.Find("default.alarm.raised", ChannelKind.Email, "en")!.Format.ShouldBe(TemplateFormat.Html);
        _h.Schemas.Kinds.Order().ShouldBe(NotificationKind.All.Select(k => k.Value).Order());
    }

    [Fact]
    public void NOT_U_124_Every_message_about_the_licence_says_one_thing_in_every_language()
    {
        string[] answers = ["issued", "rejected", "needsCorrection", "importRefused"];
        string[] problems = ["termExpired", "temporaryOveruse", "onlineValidationOverdue", "footprintMismatch", "nodeNotLicensed", "missing", "tampered", "recordsLost", "licenceOutdated", "stateUnknown", "countsDiffer", "clockRollback", "unverifiable"];
        static string Licence(string flag, string? problem = null) =>
            JsonSerializer.Serialize(new { licence = new Dictionary<string, object> { [flag] = true, ["until"] = "2027-01-20T10:00:00Z", ["problem"] = new Dictionary<string, bool> { [problem ?? "none"] = true } } });
        (string Kind, string[] Models)[] all =
        [
            ("licence.answered", [.. answers.Select(a => Licence(a))]),
            ("licence.due", [Licence("ending"), Licence("trialEnding"), Licence("copied"), .. problems.SelectMany(p => new[] { Licence("grace", p), Licence("restricted", p) })]),
        ];
        foreach (var culture in new[] { "en", "fr", "ar" })
        {
            foreach (var (kind, models) in all)
            {
                var mails = models.Select(m => Render(_h.Defaults.Find("default." + kind, ChannelKind.Email, culture)!, m, culture)).ToList();
                mails.ShouldAllBe(m => m.Subject!.Length > 0 && !m.Body.Contains("{{", StringComparison.Ordinal));
                mails.Select(m => m.Body).ShouldBeUnique();
                models.ShouldAllBe(m => Render(_h.Defaults.Find("default." + kind, ChannelKind.Sms, culture)!, m, culture).Body.Length > 0);
            }
        }

        var mail = Render(_h.Defaults.Find("default.licence.due", ChannelKind.Email, "en")!, Licence("grace", "nodeNotLicensed"), "en-GB");
        mail.Subject.ShouldBe("Problem with the licence");
        mail.Body.ShouldContain("<p>A server is not in the licence. If nothing changes, the site is restricted on 20/01/2027.</p>");
    }

    [Fact]
    public void NOT_U_125_A_scheduled_publish_that_failed_names_the_draft_in_every_language()
    {
        const string Model = """{"draft":{"name":"Night plan"}}""";
        foreach (var culture in new[] { "en", "fr", "ar" })
        {
            var mail = Render(_h.Defaults.Find("default.config.publish_failed", ChannelKind.Email, culture)!, Model, culture);
            var sms = Render(_h.Defaults.Find("default.config.publish_failed", ChannelKind.Sms, culture)!, Model, culture);
            foreach (var text in new[] { mail.Subject!, mail.Body, sms.Body })
            {
                text.ShouldContain("Night plan");
                text.ShouldNotContain("{{");
            }
        }

        NotificationKind.PublishFailed.Value.ShouldBe("config.publish_failed");
    }

    [Fact]
    public void NOT_U_013_Sms_segments_gsm7_and_ucs2()
    {
        SmsSegments.Of("Door forced").ShouldBe(new SmsSegments("gsm7", 11, 1));
        SmsSegments.Of(new string('a', 160)).Segments.ShouldBe(1);
        SmsSegments.Of(new string('a', 161)).Segments.ShouldBe(2);
        SmsSegments.Of(new string('a', 306)).Segments.ShouldBe(2);
        SmsSegments.Of(new string('a', 307)).Segments.ShouldBe(3);
        SmsSegments.Of("€[]").ShouldBe(new SmsSegments("gsm7", 6, 1)); // extension characters count twice
        SmsSegments.Of("إنذار").ShouldBe(new SmsSegments("ucs2", 5, 1));
        SmsSegments.Of(new string('ب', 71)).Segments.ShouldBe(2);
        SmsSegments.Of("Prix: 5€ 😀").Encoding.ShouldBe("ucs2");
    }

    [Fact]
    public void NOT_U_014_Preview_with_latest_alarm_data()
    {
        var alarms = new FakeAlarmQuery();
        var service = new TemplateService(_h.Config, _h.Renderer, _h.Messages, new AlarmModel(null), alarms);
        var template = _h.Defaults.Find("default.alarm.raised", ChannelKind.Sms, "en")!;

        service.Preview(template, "latest", null, ["en"]).Error.Code.Value.ShouldBe(NotificationErrors.PreviewNoSample);

        alarms.Add(FakeAlarmQuery.Alarm("Old fault", 500, _h.Clock.GetUtcNow().AddHours(-2)));
        var latest = FakeAlarmQuery.Alarm("Door forced", 20, _h.Clock.GetUtcNow().AddMinutes(-1));
        alarms.Add(latest);

        var previews = service.Preview(template, "latest", null, ["en", "fr", "ar"]).Value;
        previews.Select(p => p.Culture).ShouldBe(["en", "fr", "ar"]);
        previews[0].Body.ShouldStartWith("[Critical] Door forced");
        previews[1].Body.ShouldStartWith("[Critique] Door forced");
        previews[0].SmsEncoding.ShouldBe("gsm7");
        previews[2].SmsEncoding.ShouldBe("ucs2");
        service.Preview(template, latest.Id.Value.ToString(), null, ["en"]).Value.Single().Body.ShouldContain("Door forced");

        var custom = template with { Kind = NotificationKind.Custom, Body = "{{message.text}}" };
        service.Preview(custom, null, JsonOf("""{"message":{"text":"Hello"}}"""), ["en"]).Value.Single().Body.ShouldBe("Hello");
        service.Preview(template with { Body = "{{nope}}" }, "latest", null, ["en"]).Error.Code.Value.ShouldBe(NotificationErrors.TemplateInvalid);
    }
}
