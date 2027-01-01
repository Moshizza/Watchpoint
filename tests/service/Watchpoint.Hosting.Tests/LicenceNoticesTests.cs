using Shouldly;
using Watchpoint.Host.Modules;
using Watchpoint.Kernel.Ids;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Notifications.Contracts;
using Xunit;

namespace Watchpoint.Hosting.Tests;

[Trait("layer", "U")]
[Trait("spec", "LIC")]
public sealed class LicenceNoticesTests
{
    [Fact]
    public void LIC_U_151_Every_notice_becomes_a_message_with_a_text_of_its_own()
    {
        RecipientRef[] who = [new RecipientRef.User(UserId.From(Guid.CreateVersion7()))];
        var until = new DateTimeOffset(2027, 1, 20, 10, 0, 0, TimeSpan.Zero);
        foreach (var kind in Enum.GetValues<LicenceNoticeKind>())
        {
            var id = Guid.NewGuid();
            var request = LicenceNotices.Request(new LicenceNotice(id, kind, kind >= LicenceNoticeKind.Grace ? LicenceIssueKind.TermExpired : null, until), who);

            request.Id.ShouldBe(id);
            request.Recipients.ShouldBe(who);
            request.Kind.ShouldBe(kind <= LicenceNoticeKind.ImportRefused ? NotificationKind.LicenceAnswered : NotificationKind.LicenceDue);
            var name = char.ToLowerInvariant(kind.ToString()[0]) + kind.ToString()[1..];
            request.Model.GetProperty("licence").GetProperty(name).GetBoolean().ShouldBeTrue();
            request.Model.GetProperty("licence").TryGetProperty("problem", out var problem).ShouldBe(kind >= LicenceNoticeKind.Grace);
            if (kind >= LicenceNoticeKind.Grace)
            {
                problem.GetProperty("termExpired").GetBoolean().ShouldBeTrue();
            }
        }
    }

    [Fact]
    public void LIC_U_252_A_warning_to_a_chosen_person_has_one_recipient_one_channel_and_only_the_term_as_its_reason()
    {
        var until = new DateTimeOffset(2027, 1, 20, 10, 0, 0, TimeSpan.Zero);
        var contact = new WarningRecipient(WarningRecipientKind.Contact, Guid.CreateVersion7());
        foreach (var problem in Enum.GetValues<LicenceIssueKind>())
        {
            var id = Guid.NewGuid();
            var request = LicenceWarningPort.Request(new LicenceWarning(id, contact, WarningChannelKind.Sms, null, LicenceNoticeKind.Grace, problem, until, "LIC-1"));

            (request.Id, request.Kind).ShouldBe((id, NotificationKind.LicenceWarning));
            request.Recipients.ShouldBe([new RecipientRef.Contact(new ContactId(contact.Id))]);
            request.Channels.ShouldBe([ChannelKind.Sms]);
            var licence = request.Model.GetProperty("licence");
            licence.GetProperty("grace").GetBoolean().ShouldBeTrue();
            licence.GetProperty("id").GetString().ShouldBe("LIC-1");
            licence.TryGetProperty("problem", out _).ShouldBe(problem is LicenceIssueKind.TermExpired or LicenceIssueKind.OnlineValidationOverdue, problem.ToString());
        }

        var test = LicenceWarningPort.Request(new LicenceWarning(Guid.NewGuid(), null, WarningChannelKind.Webhook, "erp", null));
        test.Kind.ShouldBe(NotificationKind.LicenceTest);
        test.Recipients.ShouldBe([new RecipientRef.Address(ChannelKind.Webhook, "erp")]);
        test.Model.EnumerateObject().ShouldBeEmpty();
    }
}
