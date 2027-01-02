using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Watchpoint.History.Contracts;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Api.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Model.Contracts;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal;
using Watchpoint.Notifications.Internal.Adapters;
using Watchpoint.Notifications.Internal.Outbox;
using Watchpoint.Notifications.Internal.Routing;
using Watchpoint.Pipeline.Contracts;
using Xunit;
using static Watchpoint.Notifications.Tests.NotificationsHarness;

namespace Watchpoint.Notifications.Tests;

/// <summary>ALM, MNT and system-event adapters; contacts, verification, history, retention, links, translations (spec NOT §1, §5, §6.2, §12, §13).</summary>
[Trait("layer", "U")]
[Trait("spec", "NOT")]
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed partial class AdapterAndAdminTests : IDisposable
{
    private static readonly string[] Cultures = ["en", "fr", "ar"];
    private static readonly string[] Bands = ["critical", "high", "medium", "low", "info"];
    private readonly NotificationsHarness _h = new();

    public void Dispose() => _h.Dispose();

    private AlarmNotificationHook Hook() => new(_h.Router, new AlarmModel(null), _h.Outbox, _h.Unreached, _h.Clock, maintenance: _h.Maintenance);

    private AlarmNotification Asked(Alarm alarm, JsonElement? parameters = null, AlarmActionOn on = AlarmActionOn.Raised, int minute = 0) =>
        new(Guid.NewGuid(), alarm, "action", [], on, _h.Clock.GetUtcNow().AddMinutes(minute)) { Parameters = parameters };

    [Fact]
    public async Task NOT_U_030_Alm_notify_action_becomes_a_request_with_the_alarm_model()
    {
        await _h.AddChannelsAsync();
        var user = await _h.VerifiedUserAsync("Ada");
        var alarm = FakeAlarmQuery.Alarm("Door forced", 20, _h.Clock.GetUtcNow(), DeviceId.New());
        var parameters = JsonOf("{\"channels\":[\"email\"],\"template\":\"door.alert\",\"recipients\":[{\"user\":\"" + user.Value
            + "\"},{\"address\":{\"channel\":\"webhook\",\"value\":\"ops-hook\"}},{\"group\":\"not-a-guid\"}]}");
        var hook = Hook();

        var asked = Asked(alarm, parameters);
        var request = hook.ToRequest(asked);
        request.Kind.ShouldBe(NotificationKind.AlarmRaised);
        request.Recipients.ShouldBe([new RecipientRef.User(user), new RecipientRef.Address(ChannelKind.Webhook, "ops-hook")]);
        request.Channels.ShouldBe([ChannelKind.Email]);
        request.TemplateKey.ShouldBe("door.alert");
        request.Priority.ShouldBe(NotificationPriority.Critical);
        request.Context.AlarmId.ShouldBe(alarm.Id);
        request.Context.DeviceId.ShouldBe(alarm.Source.Device);
        request.Context.AlarmPartition.ShouldBe(3);
        request.Context.AlarmPriority.ShouldBe(20);
        request.Model.GetProperty("alarm").GetProperty("title").GetString().ShouldBe("Door forced");
        request.Model.GetProperty("alarm").GetProperty("priorityBand").GetString().ShouldBe("critical");
        request.Model.GetProperty("alarm").GetProperty("id").GetString().ShouldBe(alarm.Id.Value.ToString());
        request.Id.ShouldBe(asked.Id);

        (await hook.NotifyAsync(asked, Ct)).ShouldBeTrue();
        var messages = await _h.MessagesAsync();
        messages.Single().Address.ShouldBe("ada@example.com"); // the webhook recipient has no e-mail channel
        messages.Single().Subject.ShouldBe("[Critical] Door forced");
    }

    [Fact]
    public async Task NOT_U_079_The_same_notify_action_on_every_transition_sends_a_message_for_each_that_says_what_happened()
    {
        await _h.AddChannelsAsync();
        var user = await _h.VerifiedUserAsync("Ada");
        var alarm = FakeAlarmQuery.Alarm("Door forced", 20, _h.Clock.GetUtcNow(), DeviceId.New()) with { EscalationLevel = 1 };
        var parameters = JsonOf("{\"channels\":[\"email\"],\"recipients\":[{\"user\":\"" + user.Value + "\"}]}");
        AlarmNotification[] all =
        [
            Asked(alarm, parameters), Asked(alarm, parameters, AlarmActionOn.Acknowledged, 1), Asked(alarm, parameters, AlarmActionOn.Escalated, 2),
            Asked(alarm, parameters, AlarmActionOn.Resolved, 3), Asked(alarm, parameters, AlarmActionOn.Closed, 4),
            Asked(alarm, parameters, AlarmActionOn.Resolved, 5), // Active again in between.
        ];
        foreach (var notification in all)
        {
            (await Hook().NotifyAsync(notification, Ct)).ShouldBeTrue();
        }

        // The same records again, long after the deduplication window: the id keeps them out.
        _h.Clock.Advance(TimeSpan.FromHours(5));
        foreach (var notification in all)
        {
            (await Hook().NotifyAsync(notification, Ct)).ShouldBeFalse();
        }

        var messages = await _h.MessagesAsync();
        messages.Select(m => m.Subject).ShouldBe(["[Critical] Door forced", "Acknowledged: Door forced", "Escalated (level 1): Door forced", "Resolved: Door forced",
            "Closed: Door forced", "Resolved: Door forced"], ignoreOrder: true);
        messages.Select(m => m.Kind).Distinct().Order().ShouldBe(["alarm.acknowledged", "alarm.closed", "alarm.escalated", "alarm.raised", "alarm.resolved"]);
    }

    [Fact]
    public async Task NOT_U_031_Alm_escalation_step_notifies_its_groups()
    {
        await _h.AddChannelsAsync();
        var ada = await _h.VerifiedUserAsync("Ada");
        var bob = await _h.VerifiedUserAsync("Bob");
        var group = _h.Groups.Add(ada, bob);
        var alarm = FakeAlarmQuery.Alarm("Intrusion", 150, _h.Clock.GetUtcNow()) with { EscalationLevel = 2 };
        var step = new AlarmNotification(Guid.NewGuid(), alarm, "escalated", [group], AlarmActionOn.Escalated, _h.Clock.GetUtcNow());

        var request = Hook().ToRequest(step);
        request.Kind.ShouldBe(NotificationKind.AlarmEscalated);
        request.Recipients.ShouldBe([new RecipientRef.Group(group)]);
        request.Priority.ShouldBe(NotificationPriority.High);
        request.Model.GetProperty("escalation").GetProperty("level").GetInt32().ShouldBe(2);

        await Hook().NotifyAsync(step, Ct);
        var messages = await _h.MessagesAsync();
        messages.Select(m => m.RecipientId).ShouldBe([ada.Value, bob.Value], ignoreOrder: true);
        messages.ShouldAllBe(m => m.Subject == "Escalated (level 2): Intrusion");
    }

    [Fact]
    public async Task NOT_U_084_The_maintenance_at_the_time_of_the_alarm_decides_not_the_one_when_the_message_is_made()
    {
        await _h.AddChannelsAsync();
        var user = await _h.VerifiedUserAsync("Ada");
        var parameters = JsonOf("{\"channels\":[\"email\"],\"recipients\":[{\"user\":\"" + user.Value + "\"}]}");
        var alarm = FakeAlarmQuery.Alarm("Before", 20, _h.Clock.GetUtcNow());
        var hook = Hook();
        hook.PolicyNow(null).ShouldBeNull();
        var before = Asked(alarm, parameters) with { Policy = hook.PolicyNow(null) };

        var period = _h.Maintenance.Start(MaintenanceNotificationMode.Suppress);
        hook.PolicyNow(null).ShouldBe("suppress");
        var during = Asked(FakeAlarmQuery.Alarm("During", 20, _h.Clock.GetUtcNow()), parameters) with { Policy = hook.PolicyNow(null) };

        (await hook.NotifyAsync(before, Ct)).ShouldBeTrue();
        (await _h.MessagesAsync()).ShouldHaveSingleItem().Subject.ShouldBe("[Critical] Before");
        _h.Maintenance.End(period);
        (await hook.NotifyAsync(during, Ct)).ShouldBeTrue();
        (await _h.MessagesAsync()).ShouldHaveSingleItem("the site chose silence when that alarm was raised");
        (await hook.NotifyAsync(during, Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task NOT_U_085_A_late_message_says_since_when()
    {
        await _h.AddChannelsAsync();
        var user = await _h.VerifiedUserAsync("Ada");
        var parameters = JsonOf("{\"channels\":[\"email\"],\"recipients\":[{\"user\":\"" + user.Value + "\"}]}");
        var asked = Asked(FakeAlarmQuery.Alarm("Door forced", 20, _h.Clock.GetUtcNow()), parameters);
        _h.Clock.Advance(TimeSpan.FromHours(6));

        await Hook().NotifyAsync(asked, Ct);
        await Hook().NotifyAsync(asked with { Id = Guid.NewGuid(), Late = true }, Ct);

        var messages = await _h.MessagesAsync();
        messages.Count(m => m.Body.Contains("Sent late: this happened at")).ShouldBe(1);
        foreach (var culture in new[] { "en", "fr", "ar" })
        {
            foreach (var kind in new[] { "alarm.raised", "alarm.acknowledged", "alarm.resolved", "alarm.closed", "alarm.escalated" })
            {
                File.ReadAllText(Path.Combine(RepositoryRoot(), "src/service/Watchpoint.Notifications/Internal/Templates/DefaultTemplates", culture + ".json"))
                    .Split($"\"{kind}\"")[1].Split("\"sms\"")[0].ShouldContain("{{#alarm.since}}", Case.Sensitive, $"{culture} {kind}");
            }
        }
    }

    [Fact]
    public async Task NOT_U_086_A_message_that_cannot_be_made_is_refused_a_database_that_is_away_is_not_and_what_is_given_up_is_said()
    {
        await _h.AddChannelsAsync();
        var asked = Asked(FakeAlarmQuery.Alarm("Door forced", 20, _h.Clock.GetUtcNow(), DeviceId.New()));
        var broken = new AlarmNotificationHook(new Broken(), new AlarmModel(null), _h.Outbox, _h.Unreached, _h.Clock);
        await Should.ThrowAsync<AlarmNotificationRefusedException>(() => broken.NotifyAsync(asked, Ct));

        var gone = new AlarmNotificationHook(new Broken(), new AlarmModel(null), new OutboxStore(new NoDatabase()), _h.Unreached, _h.Clock);
        await Should.ThrowAsync<TimeoutException>(() => gone.NotifyAsync(asked, Ct));

        (await broken.SkipAsync(asked, AlarmNotificationSkip.Impossible, Ct)).ShouldBeTrue();
        (await broken.SkipAsync(asked, AlarmNotificationSkip.Impossible, Ct)).ShouldBeFalse();
        (await _h.Outbox.UnreachedAsync(_h.Clock.GetUtcNow().AddHours(-1), Ct)).Count.ShouldBe(1);

        // Too late to be of use is not "nobody was reached".
        (await broken.SkipAsync(asked with { Id = Guid.NewGuid() }, AlarmNotificationSkip.Outdated, Ct)).ShouldBeTrue();
        (await _h.Outbox.UnreachedAsync(_h.Clock.GetUtcNow().AddHours(-1), Ct)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task NOT_U_088_Giving_up_waits_for_a_database_that_stores_nothing_and_for_nothing_else()
    {
        await _h.AddChannelsAsync();
        var asked = Asked(FakeAlarmQuery.Alarm("Door forced", 20, _h.Clock.GetUtcNow(), DeviceId.New()));
        var hook = Hook();

        // This request alone is refused: said on the timeline, and the caller goes on.
        _h.Interceptor.Refuses = r => r.Id == asked.Id;
        await Should.ThrowAsync<AlarmNotificationRefusedException>(() => hook.SkipAsync(asked, AlarmNotificationSkip.Impossible, Ct));
        _h.Log.Records.Count(r => r.Envelope.Kind == HistoryRecordKinds.AlarmNotificationStatus).ShouldBe(1);

        // The database answers but stores nothing (full, read-only): every message waits.
        _h.Interceptor.Refuses = _ => true;
        await Should.ThrowAsync<Microsoft.EntityFrameworkCore.DbUpdateException>(() => hook.SkipAsync(asked, AlarmNotificationSkip.Impossible, Ct));
        await Should.ThrowAsync<Microsoft.EntityFrameworkCore.DbUpdateException>(() => hook.NotifyAsync(asked, Ct));

        _h.Interceptor.Refuses = _ => false;
        (await hook.NotifyAsync(asked, Ct)).ShouldBeTrue();
        (await _h.RequestsAsync()).ShouldHaveSingleItem("the probe leaves nothing behind");
    }

    [Fact]
    public async Task NOT_U_087_A_short_retention_keeps_the_ids_of_requests_as_long_as_the_log_keeps_records()
    {
        await _h.AddChannelsAsync();
        var user = await _h.VerifiedUserAsync("Ada");
        var asked = Asked(FakeAlarmQuery.Alarm("Door forced", 20, _h.Clock.GetUtcNow()),
            JsonOf("{\"channels\":[\"email\"],\"recipients\":[{\"user\":\"" + user.Value + "\"}]}"));
        await Hook().NotifyAsync(asked, Ct);
        var message = (await _h.MessagesAsync()).ShouldHaveSingleItem();
        await _h.Outbox.CompleteAsync(message.Id, null, MessageStatus.Sent, 1, null, null, null, _h.Clock.GetUtcNow(), Ct);
        _h.Options.Value.Retention = TimeSpan.FromDays(7);
        using var purger = new RetentionPurger(_h.Outbox, _h.Options, _h.Clock, NullLogger<RetentionPurger>.Instance);

        _h.Clock.Advance(TimeSpan.FromDays(29));
        await purger.PurgeAsync(Ct);
        (await _h.MessagesAsync()).ShouldBeEmpty();
        (await _h.RequestsAsync()).ShouldHaveSingleItem().Model.ShouldBe("{}", "only the id stays, not what the message said");
        (await Hook().NotifyAsync(asked, Ct)).ShouldBeFalse("a restored log reads the record again");

        _h.Clock.Advance(TimeSpan.FromDays(3));
        await purger.PurgeAsync(Ct);
        (await _h.Outbox.HasRequestAsync(asked.Id, Ct)).ShouldBeFalse();
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory!.FullName, "global.json")))
        {
            directory = directory.Parent;
        }

        return directory.FullName;
    }

    private sealed class Broken : INotificationService
    {
        public Task<Result<NotificationTicket>> SendAsync(NotificationRequest request, CancellationToken ct) => throw new FormatException("the template");

        public Task<Page<NotificationMessageDto>> QueryAsync(NotificationQuery query, PageRequest page, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class NoDatabase : Microsoft.EntityFrameworkCore.IDbContextFactory<NotificationsDbContext>
    {
        public NotificationsDbContext CreateDbContext() => throw new TimeoutException("no connection");
    }

    [Fact]
    public async Task NOT_U_077_A_maintenance_message_names_the_user_and_the_locations_the_recipient_may_see()
    {
        await _h.AddChannelsAsync();
        var initiator = await _h.VerifiedUserAsync("Initiator");
        var (all, some, none) = (await _h.VerifiedUserAsync("All"), await _h.VerifiedUserAsync("Some"), await _h.VerifiedUserAsync("None"));
        var (campus, north, south) = (LocationId.New(), LocationId.New(), LocationId.New());
        (LocationId, LocalizedName) Named(LocationId id, string name) => (id, LocalizedName.Of(name));
        _h.Locations[north] = [Named(campus, "Campus"), Named(north, "North")];
        _h.Locations[south] = [Named(campus, "Campus"), Named(south, "South")];
        _h.Rights.VisibleLocations[some] = [north]; // Not the campus: its name is not shown either.
        _h.Rights.VisibleLocations[none] = [];
        var notifier = Notifier();
        notifier.Start();
        _h.Maintenance.Start(MaintenanceNotificationMode.Continue, _h.Groups.Add(all, some, none), initiator, new MaintenanceScope(false, [north, south]));

        await notifier.HandleAsync("maintenance.started", new Dictionary<string, WpValue>(), null, Ct);

        var messages = (await _h.MessagesAsync()).ToDictionary(m => m.RecipientId!.Value);
        messages[all.Value].Subject.ShouldBe("Maintenance started: Campus / North, Campus / South");
        messages[some.Value].Subject.ShouldBe("Maintenance started: North, other locations");
        messages[none.Value].Subject.ShouldBe("Maintenance started: part of the site");
        messages.Values.ShouldAllBe(m => m.Body.Contains("by Initiator."));
        foreach (var id in new[] { campus.Value, north.Value, south.Value, initiator.Value })
        {
            messages.Values.ShouldAllBe(m => !(m.Subject + m.Body).Contains(id.ToString()));
        }
    }

    [Fact]
    public void NOT_U_078_Names_replace_every_id_of_the_model_in_the_culture_of_the_message()
    {
        var gone = UserId.New();
        var group = _h.Groups.Add();
        ResolvedRecipient To(string culture) => new("email:x", "address", null, "X", "x@example.com", true, null, false, null, culture, "UTC", [ChannelKind.Email], null, null);
        JsonElement Model(Alarm alarm, string culture) => _h.Messages.Complete(
            new NotificationRequest(NotificationKind.AlarmReminder, [], null, null, NotificationsJson.Element(new AlarmModel(null).Build(alarm)), NotificationPriority.Normal,
                new NotificationContext(Guid.CreateVersion7(), new NotificationIssuer("Alarms"))), To(culture), culture).GetProperty("alarm");
        var alarm = FakeAlarmQuery.Alarm("Door forced", 20, _h.Clock.GetUtcNow());

        Model(alarm, "en").TryGetProperty("owner", out _).ShouldBeFalse("nobody owns it");
        Model(alarm with { Owner = new AlarmOwner(null, group) }, "en").GetProperty("owner").GetString().ShouldBe("Group");
        Model(alarm with { Owner = new AlarmOwner(null, UserGroupId.New()) }, "fr").GetProperty("owner").GetString().ShouldBe("Groupe inconnu");
        var owned = Model(alarm with { Owner = new AlarmOwner(gone, null) }, "ar");
        owned.GetProperty("owner").GetString().ShouldBe("مستخدم غير معروف");
        owned.GetRawText().ShouldNotContain(gone.Value.ToString(), Case.Insensitive, "a custom template must not find the id under any name");
    }

    [Fact]
    public async Task NOT_U_032_Maintenance_notifier_start_reminders_and_end_to_the_notify_group()
    {
        await _h.AddChannelsAsync();
        var member = await _h.VerifiedUserAsync("Member");
        var initiator = await _h.VerifiedUserAsync("Initiator");
        var group = _h.Groups.Add(member);
        var notifier = Notifier();
        notifier.Start();
        var period = _h.Maintenance.Start(MaintenanceNotificationMode.Suppress, group, initiator);

        await notifier.HandleAsync("maintenance.started", new Dictionary<string, WpValue> { ["reason"] = WpValue.String("Upgrade") }, null, Ct);
        await notifier.HandleAsync("maintenance.reminder", new Dictionary<string, WpValue> { ["id"] = WpValue.String(period.Id.ToString()), ["minutesLeft"] = WpValue.Int(15) }, null, Ct);
        await notifier.HandleAsync("maintenance.reminder", new Dictionary<string, WpValue> { ["id"] = WpValue.String(period.Id.ToString()), ["minutesLeft"] = WpValue.Int(15) }, null, Ct);
        _h.Maintenance.End(period);
        await notifier.HandleAsync("maintenance.ended", new Dictionary<string, WpValue> { ["id"] = WpValue.String(period.Id.ToString()) }, null, Ct);
        await notifier.HandleAsync("maintenance.overdue", new Dictionary<string, WpValue> { ["id"] = WpValue.String(period.Id.ToString()) }, null, Ct);

        var messages = (await _h.MessagesAsync()).OrderBy(m => m.CreatedAt).ThenBy(m => m.Kind).ToList();
        messages.Select(m => (m.Kind, m.RecipientId)).ShouldBe([
            ("maintenance.started", member.Value),
            ("maintenance.reminder", member.Value), ("maintenance.reminder", initiator.Value), // reminders also go to the initiator; the duplicate is ignored
            ("maintenance.ended", member.Value),
        ], ignoreOrder: true);
        messages.Single(m => m.Kind == "maintenance.reminder" && m.RecipientId == member.Value).Subject.ShouldBe("Maintenance ends in 15 min");
        messages.Single(m => m.Kind == "maintenance.started").Subject.ShouldBe("Maintenance started: Main site", "the whole site has a name too");

        // Without a notify group only the initiator's reminders remain.
        _h.Maintenance.Start(MaintenanceNotificationMode.Continue);
        notifier.Requests("maintenance.started", new Dictionary<string, WpValue>(), null).ShouldBeEmpty();
    }

    [Fact]
    public async Task NOT_U_033_System_event_notifier_rules()
    {
        await _h.AddChannelsAsync();
        var ops = await _h.VerifiedUserAsync("Ops");
        var group = _h.Groups.Add(ops);
        var catalogue = new FakeCatalogue { ["health.degraded"] = Severity.Fault, ["health.recovered"] = Severity.Normal, ["notifications.quota.reached"] = Severity.Warning };
        var rules = new SystemEventOptions
        {
            Rules = [new SystemEventRule { Kinds = ["health.*", "notifications.quota.reached"], MinSeverity = Severity.Warning, Groups = [group.Value] }],
        };
        var notifier = new SystemEventNotifier(_h.Router, Microsoft.Extensions.Options.Options.Create(rules), _h.Clock, NullLogger<SystemEventNotifier>.Instance, catalogue, _h.Maintenance);

        var degraded = notifier.Requests("health.degraded", new Dictionary<string, WpValue> { ["component"] = WpValue.String("storage") }, null).Single();
        degraded.Kind.ShouldBe(NotificationKind.SystemEvent);
        degraded.Priority.ShouldBe(NotificationPriority.High);
        degraded.Model.GetProperty("event").GetProperty("text").GetString().ShouldBe("component: storage");
        notifier.Requests("health.recovered", new Dictionary<string, WpValue>(), null).ShouldBeEmpty(); // below the severity
        notifier.Requests("identity.accountLocked", new Dictionary<string, WpValue>(), null).ShouldBeEmpty(); // no rule
        notifier.Requests("notifications.quota.reached", new Dictionary<string, WpValue>(), null).Single().Priority.ShouldBe(NotificationPriority.Normal);

        // Through EVT's publisher: published first, then notified once per kind and entity in the dedup window.
        var inner = new RecordingPublisher();
        var publisher = new NotifyingSystemEventPublisher(inner, notifier);
        var entity = Guid.NewGuid();
        await publisher.PublishAsync("health.degraded", new Dictionary<string, WpValue>(), entity, RecordOrigin.System, Ct);
        await publisher.PublishAsync("health.degraded", new Dictionary<string, WpValue>(), entity, RecordOrigin.System, Ct);
        inner.Kinds.ShouldBe(["health.degraded", "health.degraded"]);
        inner.Ids.ShouldBeEmpty();
        var id = Guid.NewGuid();
        await publisher.PublishAsync(id, "health.degraded", new Dictionary<string, WpValue>(), entity, RecordOrigin.System, Ct);
        inner.Ids.ShouldBe([id], "the id reaches the log");
        (await _h.MessagesAsync()).Single().Subject.ShouldBe("[fault] health.degraded");
    }

    [Fact]
    public async Task NOT_U_139_An_event_of_a_script_is_written_and_then_notified_with_the_title_of_its_author()
    {
        await _h.AddChannelsAsync();
        var group = _h.Groups.Add(await _h.VerifiedUserAsync("Ops"));
        var definition = SystemEventDefinition.Create("script.doors.roomFull", Severity.Warning, ["guest"], ("guest", "string")) with { Title = "Room is full" };
        var catalogue = new FakeCatalogue();
        catalogue.Definitions[definition.Kind] = definition;
        var rules = new SystemEventOptions { Rules = [new SystemEventRule { Kinds = ["script.*"], MinSeverity = Severity.Normal, Groups = [group.Value] }] };
        var notifier = new SystemEventNotifier(_h.Router, Microsoft.Extensions.Options.Options.Create(rules), _h.Clock, NullLogger<SystemEventNotifier>.Instance, catalogue, _h.Maintenance);
        var inner = new RecordingScriptEvents();
        var events = new NotifyingScriptEvents(inner, () => notifier);
        var cause = new ScriptCause(ScriptId.New(), null, 1);
        Task Emit(Guid id) => events.EmitAsync(id, definition, new Dictionary<string, WpValue> { ["guest"] = WpValue.String("Ana") }, cause, Ct).AsTask();

        inner.Refuses = true;
        var id = Guid.NewGuid();
        await Should.ThrowAsync<InvalidOperationException>(() => Emit(id));
        (await _h.MessagesAsync()).ShouldBeEmpty("it is not in the log");
        inner.Refuses = false;
        await Emit(id);

        inner.Ids.ShouldBe([id]);
        var message = (await _h.MessagesAsync()).ShouldHaveSingleItem();
        message.Subject.ShouldBe("[warning] Room is full");
        message.Body.ShouldNotContain("Ana");
    }

    private sealed class RecordingScriptEvents : IScriptEvents
    {
        public List<Guid> Ids { get; } = [];

        public bool Refuses { get; set; }

        public ValueTask EmitAsync(Guid eventId, SystemEventDefinition definition, IReadOnlyDictionary<string, WpValue> payload, ScriptCause cause, CancellationToken ct)
        {
            if (Refuses)
            {
                throw new InvalidOperationException("the log is full");
            }

            Ids.Add(eventId);
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task NOT_U_130_A_message_about_a_system_event_leaves_personal_data_out()
    {
        var group = _h.Groups.Add(await _h.VerifiedUserAsync("Ops"));
        var catalogue = new FakeCatalogue();
        catalogue.Definitions["identity.accountLocked"] = SystemEventDefinition.Create("identity.accountLocked", Severity.Warning, ["user"], ("user", "string"), ("userId", "string"));
        var rules = new SystemEventOptions { Rules = [new SystemEventRule { Kinds = ["*"], MinSeverity = Severity.Normal, Groups = [group.Value] }] };
        var notifier = new SystemEventNotifier(_h.Router, Microsoft.Extensions.Options.Options.Create(rules), _h.Clock, NullLogger<SystemEventNotifier>.Instance, catalogue, _h.Maintenance);
        var payload = new Dictionary<string, WpValue> { ["user"] = WpValue.String("ana"), ["userId"] = WpValue.String("42") };
        string? TextOf(string kind) => notifier.Requests(kind, payload, null).Single().Model.GetProperty("event").GetProperty("text").GetString();

        TextOf("identity.accountLocked").ShouldBe("userId: 42");
        TextOf("other.event").ShouldBe(string.Empty, "what an unknown kind carries may be personal");
    }

    [Fact]
    public async Task NOT_U_075_A_system_event_is_notified_once_per_subject_in_the_window()
    {
        await _h.AddChannelsAsync();
        var group = _h.Groups.Add(await _h.VerifiedUserAsync("Ops"));
        var definition = SystemEventDefinition.Create("health.error", Severity.Fault, [], ("item", "string"), ("metric", "string"), ("value", "number")).About("item", "metric");
        var catalogue = new FakeCatalogue { ["other.event"] = Severity.Fault };
        catalogue.Definitions["health.error"] = definition;
        var rules = new SystemEventOptions { Rules = [new SystemEventRule { Kinds = ["*"], Groups = [group.Value] }] };
        var notifier = new SystemEventNotifier(_h.Router, Microsoft.Extensions.Options.Options.Create(rules), _h.Clock, NullLogger<SystemEventNotifier>.Instance, catalogue, _h.Maintenance);
        Task Error(string item, string metric, int value) => notifier.HandleAsync("health.error",
            new Dictionary<string, WpValue> { ["item"] = WpValue.String(item), ["metric"] = WpValue.String(metric), ["value"] = WpValue.Int(value) }, null, Ct);
        async Task<int> CountAsync() => (await _h.MessagesAsync()).Count;

        await Error("node.1.disk.data", "node.diskFree", 4);
        await Error("node.1.disk.logs", "node.diskFree", 4);
        await Error("db.latency", "db.latencyP95", 900);
        (await CountAsync()).ShouldBe(3, "another disk and the database are other subjects");

        await Error("node.1.disk.data", "node.diskFree", 3);
        (await CountAsync()).ShouldBe(3, "the same disk again, with another value");

        await Error("node.1.disk.data", "node.diskDaysLeft", 3);
        (await CountAsync()).ShouldBe(4, "another measure of the disk");

        // Values that run into each other are not mixed up; a long one fits.
        await Error("a", "b|c", 1);
        await Error("a|b", "c", 1);
        await Error(new string('x', 500), "m", 1);
        (await CountAsync()).ShouldBe(7);

        _h.Clock.Advance(TimeSpan.FromMinutes(11));
        await Error("node.1.disk.data", "node.diskFree", 3);
        (await CountAsync()).ShouldBe(8, "after the window");

        // Without a declared subject: once per kind and entity, as before.
        await notifier.HandleAsync("other.event", new Dictionary<string, WpValue> { ["x"] = WpValue.String("1") }, null, Ct);
        await notifier.HandleAsync("other.event", new Dictionary<string, WpValue> { ["x"] = WpValue.String("2") }, null, Ct);
        (await CountAsync()).ShouldBe(9);
        (await _h.RequestsAsync()).ShouldAllBe(r => !r.DedupKey!.Contains("disk", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NOT_U_034_Contacts_crud_and_privacy()
    {
        await _h.AddChannelsAsync();
        var actor = UserId.New();
        var id = ContactId.New();

        var invalid = await _h.Contacts.SaveAsync(id, new ContactDocument("Carl", "carl@x", "0612", "fr", "Mars/Olympus", null, null), null, actor, Ct);
        invalid.Error.Code.Value.ShouldBe(NotificationErrors.ContactInvalid);
        invalid.Error.FieldErrors.Select(f => f.Path).ShouldBe(["/email", "/phone", "/timeZone"]);
        var nowhere = (await _h.Contacts.SaveAsync(id, new ContactDocument("Carl", null, null, null, null, null, null), null, actor, Ct)).Error.FieldErrors.ShouldHaveSingleItem();
        (nowhere.Path, nowhere.Code.Value, nowhere.Args["reason"]).ShouldBe(("/email", NotificationErrors.ContactInvalid, "no_address"));

        var created = (await _h.Contacts.SaveAsync(id, new ContactDocument("Carl Contractor", "carl@contractor.example", "+33612345678", "fr", "Europe/Paris", [ChannelKind.Email], "Night shift"),
            null, actor, Ct)).Value;
        (created.Name, created.Version).ShouldBe(("Carl Contractor", 1L));
        (await _h.Contacts.SaveAsync(id, new ContactDocument("Carl", "carl@contractor.example", null, "fr", null, null, null), 7, actor, Ct))
            .Error.Code.Value.ShouldBe("common.version.conflict");
        (await _h.Contacts.SaveAsync(id, new ContactDocument("Carl C.", "carl@contractor.example", null, "fr", null, null, null), 1, actor, Ct)).Value.Version.ShouldBe(2);
        (await _h.Contacts.ListAsync(Ct)).Single().Name.ShouldBe("Carl C.");

        await _h.Router.SendAsync(Request(NotificationKind.Custom, [new RecipientRef.Contact(id)], model: """{"message":{"subject":"S","text":"T"}}"""), Ct);
        (await _h.MessagesAsync()).Single().Address.ShouldBe("carl@contractor.example");

        // Audit names the contact but never carries its personal data.
        _h.Audit.Records.Select(r => r.Action.Value).ShouldBe(["notifications.contact.created", "notifications.contact.updated"]);
        var details = _h.Audit.Records[0].Details!.Value.GetRawText();
        details.ShouldNotContain("carl@");
        details.ShouldNotContain("Carl");
        details.ShouldContain("\"redacted\"");

        // Privacy erasure: the contact goes, its addresses and bodies leave the history.
        (await _h.Contacts.EraseAsync(id, actor, Ct)).Value.ShouldBe(1);
        var erased = (await _h.MessagesAsync()).Single();
        (erased.Address, erased.RecipientLabel, erased.Body, erased.Subject).ShouldBe(("erased", "erased", string.Empty, null));
        (await _h.Contacts.GetAsync(id, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.ContactNotFound);
        (await _h.Contacts.DeleteAsync(id, actor, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.ContactNotFound);
    }

    [Fact]
    public async Task NOT_U_035_Contact_verification_codes_expiry_and_attempts()
    {
        await _h.AddChannelsAsync();
        var user = _h.Users.Add("Ada", email: "ada@example.com");
        (await _h.Verification.StartAsync(user, ChannelKind.Sms, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.RecipientNoAddress);
        (await _h.Verification.ConfirmAsync(user, ChannelKind.Email, "000000", Ct)).Error.Code.Value.ShouldBe(NotificationErrors.VerificationExpired);

        static string Code(string body) => CodeRegex().Match(body).Value;
        (await _h.Verification.StartAsync(user, ChannelKind.Email, Ct)).IsSuccess.ShouldBeTrue();
        var code = Code(await LastAsync());
        code.Length.ShouldBe(6);

        var wrong = await _h.Verification.ConfirmAsync(user, ChannelKind.Email, code == "111111" ? "222222" : "111111", Ct);
        wrong.Error.Code.Value.ShouldBe(NotificationErrors.VerificationInvalidCode);
        wrong.Error.Args["attemptsLeft"].ShouldBe(4);

        _h.Clock.Advance(TimeSpan.FromMinutes(16));
        (await _h.Verification.ConfirmAsync(user, ChannelKind.Email, code, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.VerificationExpired);

        (await _h.Verification.StartAsync(user, ChannelKind.Email, Ct)).IsSuccess.ShouldBeTrue();
        code = Code(await LastAsync());
        for (var i = 0; i < 4; i++)
        {
            (await _h.Verification.ConfirmAsync(user, ChannelKind.Email, "x", Ct)).Error.Code.Value.ShouldBe(NotificationErrors.VerificationInvalidCode);
        }

        (await _h.Verification.ConfirmAsync(user, ChannelKind.Email, "x", Ct)).Error.Code.Value.ShouldBe(NotificationErrors.VerificationTooManyAttempts);
        (await _h.Verification.ConfirmAsync(user, ChannelKind.Email, code, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.VerificationExpired);

        (await _h.Verification.StartAsync(user, ChannelKind.Email, Ct)).IsSuccess.ShouldBeTrue();
        (await _h.Verification.ConfirmAsync(user, ChannelKind.Email, Code(await LastAsync()), Ct)).IsSuccess.ShouldBeTrue();
        (await _h.Verified.GetAsync([user.Value], false, Ct)).ShouldBe([(user.Value, ChannelKind.Email, "ada@example.com")]);
    }

    [Fact]
    public async Task NOT_U_036_Messages_query_filters_and_permission()
    {
        await _h.AddChannelsAsync();
        var user = await _h.VerifiedUserAsync("Ada");
        var alarm = AlarmId.New();
        await _h.Router.SendAsync(Request(NotificationKind.AlarmRaised, [new RecipientRef.User(user)], NotificationPriority.Critical, AlarmModelJson(),
            context: new NotificationContext(Guid.NewGuid(), new NotificationIssuer("Alarms"), alarm, AlarmPriority: 50)), Ct);
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await _h.Router.SendAsync(Request(NotificationKind.Custom, [new RecipientRef.Address(ChannelKind.Webhook, "ops-hook")]), Ct);
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await _h.Router.SendAsync(Request(NotificationKind.Custom, [new RecipientRef.User(user)]), Ct);
        _h.Outcome = (_, m) => m.AlarmId is null ? DeliveryResultOk() : Contracts.Channels.DeliveryResult.Permanent("550");
        await _h.Worker.RunOnceAsync("email-default", Ct);

        async Task<IReadOnlyList<NotificationMessageDto>> Query(NotificationQuery q, int limit = 100, string? cursor = null) =>
            (await _h.Router.QueryAsync(q, new PageRequest(limit, cursor), Ct)).Items;
        (await Query(new NotificationQuery())).Select(m => m.Kind).ShouldBe(["custom", "custom", "alarm.raised"]); // newest first
        (await Query(new NotificationQuery(Status: MessageStatus.Failed))).Single().AlarmId.ShouldBe(alarm.Value);
        (await Query(new NotificationQuery(Channel: ChannelKind.Webhook))).Single().Address.ShouldBe("ops-hook");
        (await Query(new NotificationQuery(AlarmId: alarm))).Single().Status.ShouldBe(MessageStatus.Failed);
        var start = _h.Clock.GetUtcNow().AddMinutes(-2);
        (await Query(new NotificationQuery(From: start.AddMinutes(1), To: start.AddMinutes(2)))).Single().Channel.ShouldBe(ChannelKind.Webhook);

        var page = await _h.Router.QueryAsync(new NotificationQuery(), new PageRequest(2, null), Ct);
        page.Items.Count.ShouldBe(2);
        (await Query(new NotificationQuery(), 2, page.NextCursor)).Single().Kind.ShouldBe("alarm.raised");

        var app = WebApplication.CreateBuilder().Build();
        app.MapNotificationsEndpoints();
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().ToList();
        string? Permission(string pattern, string method) => endpoints.Single(e => e.RoutePattern.RawText == pattern
            && e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains(method)).Metadata.GetMetadata<PermissionRequirement>()?.Permission.Value;
        Permission("/api/v1/notifications/messages", "GET").ShouldBe("config.notifications.view");
        Permission("/api/v1/notifications/messages/{id:guid}/retry", "POST").ShouldBe("config.notifications.edit");
        Permission("/api/v1/notifications/messages/{id:guid}", "DELETE").ShouldBe("config.notifications.edit");
        Permission("/api/v1/notifications/test", "POST").ShouldBe("config.notifications.edit");
        Permission("/api/v1/notification-templates/preview", "POST").ShouldBe("config.notifications.edit");
        Permission("/api/v1/me/subscriptions", "GET").ShouldBe("operate.notifications.subscribe");
        Permission("/api/v1/notifications/callbacks/{provider}", "POST").ShouldBeNull();
    }

    [Fact]
    public async Task NOT_U_037_Retention_purge()
    {
        await _h.AddChannelsAsync();
        var user = await _h.VerifiedUserAsync("Ada");
        await _h.Router.SendAsync(Request(NotificationKind.Custom, [new RecipientRef.User(user)]), Ct);
        await _h.Worker.RunOnceAsync("email-default", Ct);
        _h.Outcome = (_, _) => Contracts.Channels.DeliveryResult.Transient("down");
        await _h.Router.SendAsync(Request(NotificationKind.Custom, [new RecipientRef.User(user)]), Ct);
        await _h.Worker.RunOnceAsync("email-default", Ct); // stays queued (retry)
        _h.Clock.Advance(TimeSpan.FromDays(80));
        await _h.Router.SendAsync(Request(NotificationKind.Custom, [new RecipientRef.User(user)]), Ct);
        _h.Clock.Advance(TimeSpan.FromDays(11));

        var purger = new RetentionPurger(_h.Outbox, _h.Options, _h.Clock, NullLogger<RetentionPurger>.Instance);
        (await purger.PurgeAsync(Ct)).ShouldBe(1);
        var left = await _h.MessagesAsync();
        left.Count.ShouldBe(2); // the queued old message and the recent one
        left.ShouldContain(m => m.Status == (short)MessageStatus.Queued && m.Attempts == 1);
        (await _h.RequestsAsync()).Count.ShouldBe(2);
        (await purger.PurgeAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task NOT_U_038_Deep_links_use_the_configured_public_web_url()
    {
        using var h = new NotificationsHarness(o => o.PublicWebUrl = "https://watchpoint.example.org/");
        await h.AddChannelsAsync();
        var user = await h.VerifiedUserAsync("Ada");
        var alarm = AlarmId.New();
        await h.Router.SendAsync(Request(NotificationKind.AlarmRaised, [new RecipientRef.User(user)], NotificationPriority.Critical, AlarmModelJson(),
            context: new NotificationContext(Guid.NewGuid(), new NotificationIssuer("Alarms"), alarm, AlarmPriority: 50)), Ct);
        var body = (await h.MessagesAsync()).Single().Body;
        body.ShouldContain($"href=\"https://watchpoint.example.org/alarms/{alarm.Value}\"");

        var request = Request(NotificationKind.AlarmRaised, [], context: new NotificationContext(Guid.NewGuid(), new NotificationIssuer("Alarms"), alarm));
        var links = h.Messages.Links(request)!;
        links["mobile"]!.GetValue<string>().ShouldBe($"watchpoint://alarms/{alarm.Value}");

        using var none = new NotificationsHarness(o => o.PublicWebUrl = null);
        await none.AddChannelsAsync();
        var other = await none.VerifiedUserAsync("Bob");
        await none.Router.SendAsync(Request(NotificationKind.Custom, [new RecipientRef.User(other)], model: """{"message":{"subject":"S","text":"T"}}"""), Ct);
        (await none.MessagesAsync()).Single().Body.ShouldNotContain("<a href");
    }

    [Theory]
    [InlineData("https://wp.example.com/", null, "https://wp.example.com/app/web")]
    [InlineData("https://wp.example.com", "https://other.example.com/x", "https://other.example.com/x")]
    [InlineData(null, null, null)]
    public void WEB_U_019_The_links_lead_to_the_address_of_the_web_client(string? web, string? named, string? expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Web:PublicUrl"] = web, ["Notifications:PublicWebUrl"] = named }).Build();
        var services = new ServiceCollection();
        services.AddWatchpointNotifications(configuration);
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IOptions<NotificationsOptions>>().Value.PublicWebUrl.ShouldBe(expected);
    }

    [Fact]
    public void NOT_U_039_Translations_cover_templates_and_errors()
    {
        var phrases = Cultures.ToDictionary(c => c, c => _h.Defaults.Find("default.alarm.raised", ChannelKind.Email, c));
        phrases.Values.ShouldAllBe(t => t != null);
        foreach (var band in Bands)
        {
            Cultures.ShouldAllBe(c => _h.Defaults.PriorityLabel(band, c) != band && _h.Defaults.PriorityLabel(band, c).Length > 0);
        }

        var codes = typeof(NotificationErrors).GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => (string)f.GetValue(null)!).ToList();
        codes.Count.ShouldBeGreaterThan(20);
        foreach (var culture in Cultures)
        {
            using var errors = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root(), "src", "ui", "packages", "i18n", "locales", culture, "errors.json")));
            foreach (var code in codes)
            {
                var node = errors.RootElement;
                foreach (var part in code.Split('.'))
                {
                    node.TryGetProperty(part, out node).ShouldBeTrue($"{culture}: errors.{code}");
                }

                node.GetString().ShouldNotBeNullOrWhiteSpace();
            }

            using var app = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root(), "src", "ui", "packages", "i18n", "locales", culture, "app.json")));
            var config = app.RootElement.GetProperty("rights").GetProperty("permission").GetProperty("config").GetProperty("notifications");
            config.GetProperty("view").GetProperty("label").GetString().ShouldNotBeNullOrWhiteSpace();
            config.GetProperty("edit").GetProperty("label").GetString().ShouldNotBeNullOrWhiteSpace();
        }
    }

    private static Contracts.Channels.DeliveryResult DeliveryResultOk() => Contracts.Channels.DeliveryResult.Sent();

    private SystemEventNotifier Notifier() =>
        new(_h.Router, Microsoft.Extensions.Options.Options.Create(new SystemEventOptions()), _h.Clock, NullLogger<SystemEventNotifier>.Instance, null, _h.Maintenance);

    private async Task<string> LastAsync() =>
        (await _h.MessagesAsync()).OrderBy(m => m.CreatedAt).ThenBy(m => m.Id).Select(m => m.Body).Last();

    internal static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "global.json")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repository root not found.");
    }

    [GeneratedRegex("[0-9]{6}")]
    private static partial Regex CodeRegex();

    private sealed class FakeCatalogue : Dictionary<string, Severity>, ISystemEventCatalogue
    {
        public IReadOnlyList<SystemEventDefinition> All => [];

        public void Register(SystemEventDefinition definition)
        {
        }

        public Dictionary<string, SystemEventDefinition> Definitions { get; } = [];

        public SystemEventDefinition? Find(string kind) =>
            Definitions.GetValueOrDefault(kind) ?? (TryGetValue(kind, out var s) ? new SystemEventDefinition(kind, s, new Model.Documents.ParameterSchema(JsonOf("{}")), kind + ".title", [], false) : null);
    }
}
