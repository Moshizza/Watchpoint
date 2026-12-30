using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Notifications.Contracts;
using Xunit;

namespace Watchpoint.Hosting.Tests;

[Trait("layer", "U")]
[Trait("spec", "CFG")]
public sealed class ConfigurationNoticesTests
{
    [Fact]
    public void CFG_U_172_A_scheduled_publish_that_failed_is_one_message_to_who_scheduled_it()
    {
        var who = UserId.From(Guid.CreateVersion7());
        var name = new LocalizedName("Night plan", new Dictionary<string, string> { ["fr"] = "Plan de nuit" });
        var now = new DateTimeOffset(2027, 1, 20, 10, 0, 0, TimeSpan.Zero);
        var draft = new Draft(DraftId.From(Guid.CreateVersion7()), name, UserId.From(Guid.CreateVersion7()), [who], DraftStatus.Scheduled, [], [], now, now, now, null, 4);

        var request = ConfigurationNotices.Request(draft, who, "fr");

        request.Kind.ShouldBe(NotificationKind.PublishFailed);
        request.Recipients.ShouldBe([new RecipientRef.User(who)]);
        request.Model.GetProperty("draft").GetProperty("name").GetString().ShouldBe("Plan de nuit");
        ConfigurationNotices.Request(draft, who, null).Model.GetProperty("draft").GetProperty("name").GetString().ShouldBe("Night plan");

        // Asked twice for the same failure it is the same message; scheduled again and failed again it is another one.
        ConfigurationNotices.Request(draft, who, "fr").Id.ShouldBe(request.Id);
        ConfigurationNotices.Request(draft with { Version = 7 }, who, "fr").Id.ShouldNotBe(request.Id);
    }
}
