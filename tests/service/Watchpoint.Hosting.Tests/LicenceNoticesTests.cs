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
}
