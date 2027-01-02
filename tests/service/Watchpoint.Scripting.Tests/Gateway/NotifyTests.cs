using System.Text.Json;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Gateway;
using Xunit;

namespace Watchpoint.Scripting.Tests.Gateway;

/// <summary>Messages of scripts to people (SCR §7).</summary>
[Trait("layer", "U")]
[Trait("spec", "SCR")]
public sealed class NotifyTests : IDisposable
{
    private const string Send = "notifications.send.script";

    private readonly FakeNotifications _notifications = new();
    private readonly FakeLogger<NotifyArea> _log = new();
    private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
    private readonly SiteHarness _site;

    public NotifyTests()
    {
        _site = new SiteHarness(new NotifyArea(_notifications, _notifications, _time, _log));
        _site.Rights.GrantAll(_site.Robot, Send);
    }

    public void Dispose() => _site.Dispose();

    private static string[] Many(params string[] all) => all;

    private static object To(object to) => new { to, subject = "S", body = "T" };

    [Fact]
    public async Task SCR_U_155_A_notification_goes_to_who_is_named_and_says_from_which_run()
    {
        var ada = _notifications.Add(RecipientType.User, "ada", new RecipientRef.User(UserId.New()));
        var guards = _notifications.Add(RecipientType.Group, "Guards", new RecipientRef.Group(UserGroupId.New()));
        var keeper = _notifications.Add(RecipientType.Contact, "Keeper", new RecipientRef.Contact(ContactId.New()));
        var night = _notifications.Add(RecipientType.Roster, "Night", new RecipientRef.Roster(RosterId.New()));
        var run = new ScriptRun(ScriptRunId.New(), 1);
        var message = new
        {
            to = new { users = Many("ada", "ada"), groups = Many("Guards"), contacts = Many("Keeper"), rosters = Many("Night") },
            channels = Many("email", "push", "email"), subject = "Gate", body = "It is open", priority = "critical",
        };

        (await _site.DispatchAsync(new ScriptApiCall(_site.Script, "doors", 1, _site.Robot, "1", "notify.send", JsonSerializer.Serialize(new[] { message })) { Run = run })).Value.ShouldBe("null");
        await _site.AnswerAsync("notify.send", To(new { users = Many("ada") }));

        var sent = _notifications.Sent[0];
        (sent.Kind, sent.Priority, sent.Context.CorrelationId).ShouldBe((NotificationKind.ScriptMessage, NotificationPriority.Critical, run.Id.Value));
        sent.Context.Issuer.ShouldBe(new NotificationIssuer("Scripting", _site.Robot, Configured: false), "it may never name an address");
        sent.Recipients.ShouldBe([ada, guards, keeper, night]);
        sent.Channels.ShouldBe([ChannelKind.Email, ChannelKind.Push]);
        sent.Model.GetRawText().ShouldBe("""{"message":{"subject":"Gate","text":"It is open"}}""");
        (_notifications.Sent[1].Channels, _notifications.Sent[1].Priority).ShouldBe((null, NotificationPriority.Normal));
    }

    [Fact]
    public async Task SCR_U_156_Without_the_right_or_a_recipient_nothing_is_sent()
    {
        var ada = _notifications.Add(RecipientType.User, "ada", new RecipientRef.User(UserId.New()));
        _notifications.Add(RecipientType.Contact, "Keeper", ada);
        _notifications.Add(RecipientType.Contact, "Keeper", new RecipientRef.Contact(ContactId.New()));
        async Task<(string, object?)> Said(object message) => await _site.RefusalAsync("notify.send", message) is var e ? (e.Code.Value, e.Args.GetValueOrDefault("name")) : default;

        (await Said(To(new { users = Many("ada", "bob") }))).ShouldBe((ScriptErrors.ApiNotFound, "bob"));
        (await Said(To(new { groups = Many("ada") }))).ShouldBe((ScriptErrors.ApiNotFound, "ada"));
        (await Said(To(new { users = Many("ada@example.com") }))).ShouldBe((ScriptErrors.ApiNotFound, "ada@example.com"));
        (await Said(To(new { users = Many("") }))).ShouldBe((ScriptErrors.ApiNotFound, ""));
        (await Said(To(new { contacts = Many("Keeper") }))).ShouldBe((ScriptErrors.ApiAmbiguousName, "Keeper"));
        (await Said(To(new { users = Array.Empty<string>() }))).Item1.ShouldBe(ScriptErrors.ApiInvalidArguments);
        (await Said(To(new { }))).Item1.ShouldBe(ScriptErrors.ApiInvalidArguments);
        _site.Rights.Scopes.TryRemove((_site.Robot, Send), out _).ShouldBeTrue();
        (await Said(To(new { users = Many("bob") }))).ShouldBe((ScriptErrors.ApiForbidden, null));
        _notifications.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task SCR_U_157_Nobody_reached_and_too_many_are_told_to_the_script()
    {
        _notifications.Add(RecipientType.User, "ada", new RecipientRef.User(UserId.New()));
        var message = To(new { users = Many("ada") });
        _notifications.Answer = (0, 0);
        (await _site.RefusalAsync("notify.send", message)).Code.Value.ShouldBe(ScriptErrors.NotifyNobody);
        _notifications.Answer = (0, 1);
        await _site.AnswerAsync("notify.send", message);
        _notifications.Answer = (1, 0);
        for (var i = 2; i < NotifyArea.PerMinute; i++)
        {
            await _site.RefusalAsync("notify.send", To(new { users = Many("bob") }));
            await _site.AnswerAsync("notify.send", message);
        }

        var refused = await _site.RefusalAsync("notify.send", message);
        (refused.Code.Value, refused.Args["max"]).ShouldBe((ScriptErrors.LimitNotifications, NotifyArea.PerMinute));
        await _site.RefusalAsync("notify.send", message);
        _log.Entries.ShouldHaveSingleItem();
        _notifications.Sent.Count.ShouldBe(NotifyArea.PerMinute);
        _time.Advance(TimeSpan.FromSeconds(6));
        await _site.AnswerAsync("notify.send", message);
    }

    /// <summary>The notifications, without any address.</summary>
    private sealed class FakeNotifications : INotificationService, INotificationReach
    {
        private readonly List<(RecipientType Type, string Name, RecipientRef Recipient)> _known = [];

        public List<NotificationRequest> Sent { get; } = [];

        public (int Messages, int Suppressed) Answer { get; set; } = (1, 0);

        public RecipientRef Add(RecipientType type, string name, RecipientRef recipient)
        {
            _known.Add((type, name, recipient));
            return recipient;
        }

        public Task<Result<NotificationTicket>> SendAsync(NotificationRequest request, CancellationToken ct)
        {
            Sent.Add(request);
            return Task.FromResult<Result<NotificationTicket>>(new NotificationTicket(Guid.NewGuid(), Answer.Messages, Suppressed: Answer.Suppressed));
        }

        public Task<IReadOnlyList<RecipientRef>> FindAsync(RecipientType type, string idOrName, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RecipientRef>>([.. _known.Where(k => k.Type == type && k.Name == idOrName).Select(k => k.Recipient)]);

        public Task<Page<NotificationMessageDto>> QueryAsync(NotificationQuery query, PageRequest page, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<ReachablePerson>> PeopleAsync(IReadOnlyList<RecipientRef> recipients, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> NamesAsync(IReadOnlyList<RecipientRef> recipients, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<ReadyChannel>> ChannelsAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<NotificationMessageDto>> MessagesAsync(IReadOnlyCollection<Guid> requests, CancellationToken ct) => throw new NotSupportedException();
    }
}
