using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Configuration;
using Watchpoint.Alarms.Internal.Procedures;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Configuration.Contracts;
using Watchpoint.History.Internal.Configuration;
using Watchpoint.History.Internal.Policies;
using Watchpoint.Host.Modules;
using Watchpoint.Identity.Contracts;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.IntegrationTests.Rights;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Time;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal;
using Watchpoint.Notifications.Internal.Contacts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Reports.Internal.Model;
using Watchpoint.Reports.Internal.Storage;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Contracts.RightsCopy;
using Watchpoint.Rights.Internal.Copy;
using Watchpoint.Rights.Internal.Evaluation;
using Watchpoint.Scheduling;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;
using RuleSet = Watchpoint.Alarms.RuleSet;

namespace Watchpoint.IntegrationTests.Configuration;

/// <summary>
/// The live documents and appliers of SCH, HIS and IDN end to end (spec CFG §13, T3.02b2): apply, reload after a restart, conflict, rollback of a
/// version, and nothing left when a module that applies later refuses.
/// </summary>
[Trait("layer", "I")]
[Trait("spec", "CFG")]
public sealed partial class ModuleConfigIntegrationTests(PostgresContainerFixture postgres)
{
    private static readonly UserId _alice = UserId.From(Guid.Parse("0a000000-0000-0000-0000-00000000a11c"));

    private static readonly string[] _editorPermissions = ["config.users.edit", "config.publish"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CFG_I_010_Calendars_and_holiday_sets_publish_reload_conflict_and_roll_back()
    {
        await using var node = await StartAsync("i010", new SchedulingModule());
        var france = Guid.CreateVersion7();
        var office = Guid.CreateVersion7();
        var monday = new DateTimeOffset(2026, 7, 13, 10, 0, 0, TimeSpan.Zero);
        string Calendar(string end) => $$"""
            {"key":"office","name":{"default":"Office"},"timeZone":"UTC","weekly":{"monday":[{"start":"08:00","end":"{{end}}"}],"tuesday":[{"start":"08:00","end":"{{end}}"}]},
             "exceptions":[{"date":"2026-07-20","mode":"closed","note":"Works"}],"holidaySets":[{"set":"{{france}}","mode":"closed"}],"validFrom":"2026-01-01"}
            """;

        // Apply: both objects in one publish, in force at once.
        await PublishAsync(node,
            ("scheduling.calendar", office, EntryOperation.Create, Calendar("18:00")),
            ("scheduling.holidaySet", france, EntryOperation.Create, """{"name":{"default":"France"},"country":"FR","days":[{"date":"2020-07-14","name":{"default":"Bastille Day"},"yearly":true}]}"""));
        Calendars(node).IsActive("office", monday).ShouldBeTrue();
        Calendars(node).IsActive("office", monday.AddDays(1)).ShouldBeFalse("a holiday");
        Calendars(node).IsActive("office", monday.AddDays(7)).ShouldBeFalse("an exception");
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_scheduling.calendars WHERE key = 'office' AND row_version = 1", Ct)).ShouldBe(1);

        // Deleting a holiday set a calendar uses is refused while editing.
        var delete = await DraftAsync(node, ("scheduling.holidaySet", france, EntryOperation.Delete, null));
        delete.Problems.ShouldContain(p => p.Code == ConfigurationErrors.ReferenceInUse);

        // Reload: a restarted node evaluates what was published.
        await node.RestartAsync(Ct);
        Calendars(node).IsActive("office", monday).ShouldBeTrue();
        Calendars(node).IsActive("office", monday.AddDays(1)).ShouldBeFalse();

        // Conflict: the second of two drafts of one version is refused.
        var first = await DraftAsync(node, ("scheduling.calendar", office, EntryOperation.Update, Calendar("20:00")));
        var second = await DraftAsync(node, ("scheduling.calendar", office, EntryOperation.Update, Calendar("12:00")));
        (await TryPublishAsync(node, first)).IsSuccess.ShouldBeTrue(node.Problems());
        (await TryPublishAsync(node, second)).Error.Code.Value.ShouldBe(ConfigurationErrors.PublishConflict);
        Calendars(node).IsActive("office", monday.AddHours(9)).ShouldBeTrue("open until 20:00");

        // Rollback of the version restores the whole document.
        await RollbackAsync(node, 2);
        Calendars(node).IsActive("office", monday.AddHours(9)).ShouldBeFalse();
        Calendars(node).IsActive("office", monday.AddDays(7)).ShouldBeFalse("the exception is still there");

        // A later module refuses: neither the database nor the memory changes, and the next publish works.
        await RefuseLaterAsync(node, ("scheduling.calendar", office, EntryOperation.Update, Calendar("23:00")));
        Calendars(node).IsActive("office", monday.AddHours(12)).ShouldBeFalse();
        (await node.ScalarAsync<long>("SELECT row_version FROM wp_scheduling.calendars WHERE key = 'office'", Ct)).ShouldBe(3);
        await PublishAsync(node, ("scheduling.calendar", office, EntryOperation.Delete, null), ("scheduling.holidaySet", france, EntryOperation.Delete, null));
        Calendars(node).Get("office").IsSuccess.ShouldBeFalse();
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_scheduling.holiday_sets", Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task CFG_I_033_Calendars_and_alarm_rules_follow_the_time_zone_of_the_site()
    {
        await using var node = await StartAsync("i033", new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new AlarmsModule());
        var (site, own) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var monday = new DateTimeOffset(2026, 1, 5, 8, 30, 0, TimeSpan.Zero);
        string Calendar(string key, string zone) => $$$"""{"key":"{{{key}}}","name":{"default":"{{{key}}}"},{{{zone}}}"weekly":{"monday":[{"start":"09:00","end":"18:00"}]}}""";
        string Site(string zone) => $$"""{"name":{"default":"HQ"},"timeZone":"{{zone}}"}""";
        var siteId = node.Registry.Site.Id.Value;
        string AlarmsZone() => node.Services.GetRequiredService<Func<SiteTimeZone>>()().Id;
        await PublishAsync(node, ("registry.site", siteId, EntryOperation.Update, Site("UTC")),
            ("scheduling.calendar", site, EntryOperation.Create, Calendar("site", "")), ("scheduling.calendar", own, EntryOperation.Create, Calendar("own", "\"timeZone\":\"UTC\",")));
        Calendars(node).IsActive("site", monday).ShouldBeFalse();
        AlarmsZone().ShouldBe("UTC");

        var announced = new System.Collections.Concurrent.ConcurrentQueue<string>();
        Calendars(node).Changed += (_, e) => announced.Enqueue(e.CalendarKey);
        await PublishAsync(node, ("registry.site", siteId, EntryOperation.Update, Site("Europe/Paris")));
        Calendars(node).IsActive("site", monday).ShouldBeTrue("half past nine in Paris");
        Calendars(node).IsActive("own", monday).ShouldBeFalse();
        announced.ShouldBe(["site"]);
        AlarmsZone().ShouldBe("Europe/Paris");

        await node.RestartAsync(Ct);
        Calendars(node).IsActive("site", monday).ShouldBeTrue();
        AlarmsZone().ShouldBe("Europe/Paris");
    }

    [Fact]
    public async Task CFG_I_011_Retention_and_policy_overrides_publish_reload_conflict_and_roll_back()
    {
        await using var node = await StartAsync("i011", new StateModule(), new HistoryModule());
        await CheckHistoryAsync(node, sql => node.ScalarAsync<long>(sql, Ct));
    }

    [Fact]
    public async Task CFG_I_011_History_in_its_own_database_takes_its_configuration_from_the_configuration_database()
    {
        await postgres.StartAsync(Ct);
        await using var history = await postgres.CreateDatabaseAsync("cfgmod.i011.history", Ct);
        var cs = new NpgsqlConnectionStringBuilder(history.ConnectionString);
        await using var node = await StartAsync("i011sep", new Dictionary<string, string?>
        {
            ["Database:Databases:history:Host"] = cs.Host,
            ["Database:Databases:history:Port"] = cs.Port.ToString(CultureInfo.InvariantCulture),
            ["Database:Databases:history:Name"] = cs.Database,
            ["Database:Databases:history:Username"] = cs.Username,
            ["Database:Databases:history:PasswordDev"] = cs.Password,
            ["Database:Databases:history:Tls"] = "Disable",
            ["Database:Stores:History"] = "history",
        }, null, new StateModule(), new HistoryModule());

        await CheckHistoryAsync(node, async sql =>
        {
            await using var connection = new NpgsqlConnection(history.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(sql, connection);
            return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), CultureInfo.InvariantCulture);
        });
    }

    /// <param name="node">The node.</param>
    /// <param name="historyScalar">A query on the history database.</param>
    private static async Task CheckHistoryAsync(ConnectionNode node, Func<string, Task<long>> historyScalar)
    {
        var settings = HistoryDocuments.SettingsId;
        var policy = Guid.CreateVersion7();
        string Retention(int events) => $$$"""
            {"retentionDays":{"events":{{{events}}},"alarms":1095,"commands":365,"propertyChanges":90,"aggregates":1095,"personalFields":30}}
            """;
        string Policy(string mode) => $$"""{"scope":"type","typeId":"ac.door","path":"temperature.value","mode":"{{mode}}","kind":"absolute","threshold":2}""";
        async Task EventsPolicyBecomesAsync(long days)
        {
            // Applied by the history service after the commit.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TestTimeouts.Container);
            using var poll = new PeriodicTimer(TestTimeouts.PollInterval, TimeProvider.System);
            while (await historyScalar("SELECT coalesce(max(extract(day from (config->>'drop_after')::interval)), 0)::bigint FROM timescaledb_information.jobs WHERE hypertable_name = 'events' AND proc_name LIKE '%retention%'") != days)
            {
                await poll.WaitForNextTickAsync(timeout.Token);
            }
        }

        async Task<HistoryMode> ModeAsync()
        {
            var policies = node.Services.GetRequiredService<PolicyResolver>();
            await policies.RefreshAsync(Ct);
            return policies.Resolve(DeviceId.New(), new TypeRef(TypeId.FromTrusted("ac.door"), SemVersion.Parse("1.0.0").Value), "temperature.value").Mode;
        }

        // Apply: the running service uses both at once.
        await ModeAsync();
        await PublishAsync(node, ("history.settings", settings, EntryOperation.Update, Retention(200)), ("history.policyOverride", policy, EntryOperation.Create, Policy("deadband")));
        (await ModeAsync()).ShouldBe(HistoryMode.Deadband);
        await EventsPolicyBecomesAsync(200);

        // Reload: a restarted node reads what was published.
        await node.RestartAsync(Ct);
        (await ModeAsync()).ShouldBe(HistoryMode.Deadband);
        var live = await node.Services.GetRequiredService<IConfigObjectTypeRegistry>().Find("history.settings")!.LoadAsync(settings, Ct);
        live!.Version.ShouldBe(1);
        live.Content.GetProperty("retentionDays").GetProperty("events").GetInt32().ShouldBe(200);

        // Conflict: the second of two drafts of one version is refused.
        var first = await DraftAsync(node, ("history.settings", settings, EntryOperation.Update, Retention(150)), ("history.policyOverride", policy, EntryOperation.Update, Policy("none")));
        var second = await DraftAsync(node, ("history.settings", settings, EntryOperation.Update, Retention(120)));
        (await TryPublishAsync(node, first)).IsSuccess.ShouldBeTrue(node.Problems());
        (await TryPublishAsync(node, second)).Error.Code.Value.ShouldBe(ConfigurationErrors.PublishConflict);
        (await ModeAsync()).ShouldBe(HistoryMode.None);

        // Rollback of the version.
        await RollbackAsync(node, 2);
        (await ModeAsync()).ShouldBe(HistoryMode.Deadband);
        await EventsPolicyBecomesAsync(200);

        // A later module refuses: nothing changes, and the next publish works.
        await RefuseLaterAsync(node, ("history.settings", settings, EntryOperation.Update, Retention(50)), ("history.policyOverride", policy, EntryOperation.Delete, null));
        (await ModeAsync()).ShouldBe(HistoryMode.Deadband);
        (await node.ScalarAsync<int>("SELECT retention_days FROM wp_historyconfig.settings WHERE category = 'events'", Ct)).ShouldBe(200);
        await PublishAsync(node, ("history.policyOverride", policy, EntryOperation.Delete, null));
        (await ModeAsync()).ShouldNotBe(HistoryMode.Deadband);
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_historyconfig.policy_overrides", Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task CFG_I_012_User_groups_and_grants_publish_reload_conflict_and_roll_back()
    {
        var users = new RightsCopyIntegrationTests.TestDirectory();
        var publisher = users.Add("publisher", admin: true);
        var guard = users.Add("guard");
        await using var node = await StartAsync("i012", [], services =>
        {
            services.TryAddSingleton<IRightsUserLookup>(users);
            services.TryAddSingleton<ICopyDirectory>(users);
            services.TryAddSingleton<IUserBulkActions, RightsCopyIntegrationTests.NoBulkActions>();
        }, new RightsModule());
        var group = Guid.CreateVersion7();
        string Group(string name) => $$"""{"name":{"default":"{{name}}"},"members":["{{guard.Value}}"],"managers":[]}""";
        string Grants(string permission) => $$$"""{"grants":[{"permission":"{{{permission}}}","scope":{"everything":true}}]}""";
        IReadOnlyList<string> Held() => [.. node.Services.GetRequiredService<IGrantStore>().GetGrants(guard).Select(g => g.Permission.Value)];
        string Name() => node.Services.GetRequiredService<IUserGroupService>().Get(UserGroupId.From(group)).Value.Name.Default;

        // Apply, by the publisher.
        await PublishAsync(node, publisher, ("rights.userGroup", group, EntryOperation.Create, Group("Guards")), ("rights.grants", guard.Value, EntryOperation.Create, Grants("alarms.view")));
        Held().ShouldBe(["alarms.view"]);
        node.Services.GetRequiredService<IGrantStore>().GetGrants(guard).Single().CreatedBy.ShouldBe(publisher);

        // Reload after a restart: the version is still the one an open draft started from.
        var first = await DraftAsync(node, publisher, ("rights.grants", guard.Value, EntryOperation.Update, Grants("alarms.acknowledge")), ("rights.userGroup", group, EntryOperation.Update, Group("Night guards")));
        var second = await DraftAsync(node, publisher, ("rights.grants", guard.Value, EntryOperation.Update, Grants("alarms.mute")));
        await node.RestartAsync(Ct);
        Held().ShouldBe(["alarms.view"]);
        Name().ShouldBe("Guards");

        // Conflict: as many grants as before, but not the same.
        (await TryPublishAsync(node, first)).IsSuccess.ShouldBeTrue(node.Problems());
        (await TryPublishAsync(node, second)).Error.Code.Value.ShouldBe(ConfigurationErrors.PublishConflict);
        Name().ShouldBe("Night guards");

        // Rollback of the version.
        await RollbackAsync(node, publisher, 2);
        Held().ShouldBe(["alarms.view"]);
        Name().ShouldBe("Guards");

        // A later module refuses: nothing changes, and the direct writes go on.
        await RefuseLaterAsync(node, publisher, ("rights.grants", guard.Value, EntryOperation.Delete, null), ("rights.userGroup", group, EntryOperation.Delete, null));
        Held().ShouldBe(["alarms.view"]);
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_rights.user_group_members", Ct)).ShouldBe(1);
        await node.Services.GetRequiredService<IGrantStore>().ReplaceAsync(guard, [], Ct);
        (await node.Services.GetRequiredService<IUserGroupService>().DeleteAsync(UserGroupId.From(group), publisher, Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task CFG_I_013_An_existing_database_keeps_its_history_and_its_history_configuration()
    {
        await using var node = await StartAsync("i013", new StateModule(), new HistoryModule(), new SchedulingModule());
        var store = node.Services.GetRequiredService<IHistoryStore>();
        await HistoryReadyAsync(node);

        // The database as the version before T3.02b2 leaves it: neither schema, and history with rows, some written by hand as HIS §6 and §8 said.
        var device = Guid.CreateVersion7();
        var row = new HistoryPropertyRow(DateTimeOffset.UtcNow.AddMinutes(-5), device, "temperature.value", 21.5m, null, null, null, 0, null, Guid.CreateVersion7());
        (await store.WritePropertyChangesAsync([row], Ct)).ShouldBe(1);
        await ExecuteAsync(node, """
            DROP SCHEMA wp_historyconfig CASCADE;
            DROP SCHEMA wp_scheduling CASCADE;
            INSERT INTO wp_history.settings (category, retention_days) VALUES ('events', 200);
            INSERT INTO wp_history.policy_overrides (scope, key, path, policy) VALUES ('type', 'ac.door', 'temperature.value', '{"mode":"deadband","type":"absolute","threshold":2}');
            """);

        await node.RestartAsync(Ct);
        await HistoryReadyAsync(node);

        // The history is where it was and still found; new rows go to the same table.
        store = node.Services.GetRequiredService<IHistoryStore>();
        (await store.GetLastPropertyRowsAsync([(device, "temperature.value")], Ct)).Single().RecordId.ShouldBe(row.RecordId);
        (await store.WritePropertyChangesAsync([row, row with { RecordId = Guid.CreateVersion7(), Time = row.Time.AddMinutes(1) }], Ct)).ShouldBe(1, "the old row is known");
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_history.property_changes WHERE device_id = @d", Ct, ("d", device))).ShouldBe(2);
        (await node.ScalarAsync<long>("SELECT count(*) FROM information_schema.tables WHERE table_name IN ('events', 'alarms', 'alarm_timeline', 'commands', 'property_changes') AND table_schema <> 'wp_history'", Ct))
            .ShouldBe(0);

        // What was configured is in force, and is now a document that can be edited.
        var types = node.Services.GetRequiredService<IConfigObjectTypeRegistry>();
        var settings = (await types.Find("history.settings")!.LoadAsync(HistoryDocuments.SettingsId, Ct))!;
        settings.Version.ShouldBe(1);
        settings.Content.GetProperty("retentionDays").GetProperty("events").GetInt32().ShouldBe(200);
        var overrides = new List<ConfigDocument>();
        await foreach (var document in types.Find("history.policyOverride")!.ListAsync(new ConfigListQuery(), Ct))
        {
            overrides.Add(document);
        }

        overrides.Single().Content.GetProperty("mode").GetString().ShouldBe("deadband");
        await PublishAsync(node, ("history.policyOverride", overrides[0].Ref.Id, EntryOperation.Update, """{"scope":"type","typeId":"ac.door","path":"temperature.value","mode":"none"}"""));

        // Another restart does not take the old rows over a second time.
        await node.RestartAsync(Ct);
        (await node.ScalarAsync<string>("SELECT policy->>'mode' FROM wp_historyconfig.policy_overrides", Ct)).ShouldBe("none");
    }

    [Fact]
    public async Task CFG_I_016_A_used_calendar_goes_only_with_its_users()
    {
        var users = new RightsCopyIntegrationTests.TestDirectory();
        var publisher = users.Add("publisher", admin: true);
        var guard = users.Add("guard");
        await using var node = await StartAsync("i016", [], services =>
        {
            services.TryAddSingleton<IRightsUserLookup>(users);
            services.TryAddSingleton<ICopyDirectory>(users);
            services.TryAddSingleton<IUserBulkActions, RightsCopyIntegrationTests.NoBulkActions>();
        }, new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new RightsModule(), new AlarmsModule());
        var office = Guid.CreateVersion7();
        var rule = new AlarmRule
        {
            Id = AlarmRuleId.New(),
            Key = "it.cal.forced",
            Name = LocalizedName.Of("Forced door"),
            Scope = new RuleScope { TypeKeys = ["ac.door"] },
            Trigger = new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.OnEvent(["doorPosition.closedAgain"])),
            Priority = 300,
            Lifecycle = new LifecyclePolicy(),
            ActiveCalendar = "always",
        };
        const string always = """
            {"key":"always","name":{"default":"Always"},"timeZone":"UTC","weekly":{"monday":[{"start":"00:00","end":"24:00"}],"tuesday":[{"start":"00:00","end":"24:00"}],
             "wednesday":[{"start":"00:00","end":"24:00"}],"thursday":[{"start":"00:00","end":"24:00"}],"friday":[{"start":"00:00","end":"24:00"}],
             "saturday":[{"start":"00:00","end":"24:00"}],"sunday":[{"start":"00:00","end":"24:00"}]}}
            """;
        bool Allowed() => node.Services.GetRequiredService<IRightsEvaluator>().HasPermission(guard, PermissionCode.FromTrusted("alarms.view"), DateTimeOffset.UtcNow);
        bool RuleRuns() => node.Services.GetRequiredService<RuleSet>().Index.Rules.Any(r => r.Rule.Id == rule.Id)
            && node.Services.GetRequiredService<ICalendarProbe>().IsActive("always", DateTimeOffset.UtcNow);
        await PublishAsync(node, publisher, ("scheduling.calendar", office, EntryOperation.Create, always));
        await PublishAsync(node, publisher, (AlarmDocuments.RuleType, rule.Id.Value, EntryOperation.Create, AlarmDocuments.Of(rule).Content.GetRawText()),
            ("rights.grants", guard.Value, EntryOperation.Create, """{"grants":[{"permission":"alarms.view","scope":{"everything":true},"schedule":"always"}]}"""));
        Allowed().ShouldBeTrue();
        RuleRuns().ShouldBeTrue();

        // Alone the calendar does not go: the rule and the grant would silently stop.
        var refused = await TryPublishAsync(node, await DraftAsync(node, publisher, ("scheduling.calendar", office, EntryOperation.Delete, null)));
        Allowed().ShouldBeTrue("the grant still applies");
        RuleRuns().ShouldBeTrue("the rule still runs");
        refused.Error.Code.Value.ShouldBe(SchedulingErrors.CalendarInUseCode);
        refused.Error.Kind.ShouldBe(ErrorKind.Conflict);
        refused.Error.Args["count"].ShouldBe(2);

        // With only one of its users it does not go either; with both it does.
        var half = await DraftAsync(node, publisher, ("scheduling.calendar", office, EntryOperation.Delete, null), (AlarmDocuments.RuleType, rule.Id.Value, EntryOperation.Delete, null));
        (await TryPublishAsync(node, half)).Error.Args["count"].ShouldBe(1);
        await PublishAsync(node, publisher, ("scheduling.calendar", office, EntryOperation.Delete, null), (AlarmDocuments.RuleType, rule.Id.Value, EntryOperation.Delete, null),
            ("rights.grants", guard.Value, EntryOperation.Delete, null));
        Calendars(node).Get("always").IsSuccess.ShouldBeFalse();

        // The rollback brings all three back, and they work.
        await RollbackAsync(node, publisher, 3);
        Allowed().ShouldBeTrue();
        await Eventually.UntilAsync(RuleRuns, ct: Ct);
    }

    [Fact]
    public async Task CFG_I_014_Users_publish_with_their_groups_and_rights_reload_conflict_and_roll_back()
    {
        await using var node = await StartAsync("i014", new IdentityModule(), new RightsModule());
        IUserDirectory Users() => node.Services.GetRequiredService<IUserDirectory>();
        var admin = await UserAsync(node, "chief", administrator: true);
        var second = await UserAsync(node, "deputy", administrator: true);
        var editor = await EditorAsync(node);
        var guard = UserId.New();
        var group = Guid.CreateVersion7();
        string User(string name, string more = "") => $$"""{"login":"guard","displayName":"{{name}}","language":"fr"{{more}}}""";
        string Admin(string login, bool administrator) => $$"""{"login":"{{login}}","displayName":"{{login}}","administrator":{{(administrator ? "true" : "false")}}}""";

        // Apply: a user with their group and their rights in one publish. The preview says that there is no password.
        var first = await DraftAsync(node, admin, ("identity.user", guard.Value, EntryOperation.Create, User("Guard")),
            ("rights.userGroup", group, EntryOperation.Create, $$"""{"name":{"default":"Guards"},"members":["{{guard.Value}}"],"managers":[]}"""),
            ("rights.grants", guard.Value, EntryOperation.Create, """{"grants":[{"permission":"alarms.view","scope":{"everything":true}}]}"""));
        first.Problems.Select(p => (p.Severity, p.Code)).ShouldBe([(ProblemSeverity.Warning, "identity.user.no_password")]);
        (await TryPublishAsync(node, first)).IsSuccess.ShouldBeTrue(node.Problems());
        Users().Get(guard).Value.Language.ShouldBe("fr");
        node.Services.GetRequiredService<IGrantStore>().GetGrants(guard).ShouldHaveSingleItem();
        (await SignInAsync(node, "guard")).Error.Code.Value.ShouldBe("identity.signin.invalid_credentials");
        (await Users().SetPasswordAsync(guard, UserPassword, false, new Watchpoint.Identity.Contracts.ChangeContext(admin, "test"), Ct)).IsSuccess.ShouldBeTrue();

        // A user somebody still refers to is not deleted.
        (await DraftAsync(node, admin, ("identity.user", guard.Value, EntryOperation.Delete, null))).Problems.ShouldContain(p => p.Code == ConfigurationErrors.ReferenceInUse);

        // Reload after a restart; signing in meanwhile outdates no draft, another edit does.
        var one = await DraftAsync(node, admin, ("identity.user", guard.Value, EntryOperation.Update, User("Night guard", ",\"validFrom\":\"2026-01-01T00:00:00.1234567Z\",\"allowedClients\":[\"web\"]")));
        var two = await DraftAsync(node, admin, ("identity.user", guard.Value, EntryOperation.Update, User("Day guard")));
        await node.RestartAsync(Ct);
        Users().Get(guard).Value.DisplayName.ShouldBe("Guard");
        (await SignInAsync(node, "guard")).IsSuccess.ShouldBeTrue();
        (await TryPublishAsync(node, one)).IsSuccess.ShouldBeTrue(node.Problems());
        (await TryPublishAsync(node, two)).Error.Code.Value.ShouldBe(ConfigurationErrors.PublishConflict);
        Users().Get(guard).Value.AllowedClients.ShouldBe([ClientKind.Web]);
        node.Services.GetRequiredService<ISessionRegistry>().ListActive(new SessionQuery(guard)).ShouldHaveSingleItem();

        // Rollback, after a sign-in, and after a restart read the stored instant back: the version is still the published one.
        (await SignInAsync(node, "guard")).IsSuccess.ShouldBeTrue();
        await node.RestartAsync(Ct);
        var live = (await node.Services.GetRequiredService<IConfigObjectTypeRegistry>().Find("identity.user")!.LoadAsync(guard.Value, Ct))!;
        var published = (await node.Services.GetRequiredService<IVersionService>().GetAsync(2, Ct)).Value.Entries.Single();
        JsonElement.DeepEquals(live.Content, published.After!.Value).ShouldBeTrue(live.Content.GetRawText());
        live.Version.ShouldBe(published.NewVersion);
        await RollbackAsync(node, admin, 2);
        Users().Get(guard).Value.DisplayName.ShouldBe("Guard");
        Users().Get(guard).Value.ValidFrom.ShouldBeNull();

        // Nobody publishes themselves or others into rights they do not have, whoever owns the draft; the last administrators stay.
        (await TryPublishAsync(node, await DraftAsync(node, editor, ("identity.user", guard.Value, EntryOperation.Update, User("Guard", ",\"administrator\":true"))))).Error.Code.Value.ShouldBe(ConfigurationErrors.PublishInvalid);
        (await TryPublishAsync(node, await DraftAsync(node, editor, ("identity.user", admin.Value, EntryOperation.Update, Admin("chief", false))))).Error.Code.Value.ShouldBe(ConfigurationErrors.PublishInvalid);
        var both = await DraftAsync(node, editor, ("identity.user", admin.Value, EntryOperation.Update, Admin("chief", false)), ("identity.user", second.Value, EntryOperation.Delete, null));
        both.Problems.Select(p => p.Code).Order().ShouldBe(["identity.user.admin_required", "identity.user.admin_required", "identity.user.last_administrator"]);

        // A later module refuses: nothing changes, the sessions from before the restart go on, and direct changes too. Then the user is
        // disabled: the sessions end. (No sign-in here: the token library caches the signer of the node's previous start in this process.)
        await RefuseLaterAsync(node, admin, ("identity.user", guard.Value, EntryOperation.Update, User("Guard", ",\"enabled\":false")), ("identity.user", second.Value, EntryOperation.Update, Admin("deputy", false)));
        Users().Get(second).Value.Administrator.ShouldBeTrue();
        node.Services.GetRequiredService<ISessionRegistry>().ListActive(new SessionQuery(guard)).ShouldNotBeEmpty();
        (await Users().UpdateAsync(second, new UserUpdate(Notes: "direct"), Users().Get(second).Value.Version, new Watchpoint.Identity.Contracts.ChangeContext(admin, "test"), Ct)).IsSuccess.ShouldBeTrue();
        await PublishAsync(node, admin, ("identity.user", guard.Value, EntryOperation.Update, User("Guard", ",\"enabled\":false")));
        node.Services.GetRequiredService<ISessionRegistry>().ListActive(new SessionQuery(guard)).ShouldBeEmpty();

        // Deleted with everything that names them, and brought back by a rollback: the same id, without a password.
        await PublishAsync(node, admin, ("identity.user", guard.Value, EntryOperation.Delete, null), ("rights.userGroup", group, EntryOperation.Delete, null), ("rights.grants", guard.Value, EntryOperation.Delete, null));
        Users().Get(guard).IsSuccess.ShouldBeFalse();
        await RollbackAsync(node, admin, await node.ScalarAsync<long>("SELECT max(version) FROM wp_config.versions", Ct));
        Users().Get(guard).Value.DisplayName.ShouldBe("Guard");
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_identity.users WHERE login = 'guard' AND password_hash IS NULL AND deleted_at IS NULL", Ct)).ShouldBe(1);

        // No password and no hash in a draft, a version or its diff.
        (await ConfigurationTextAsync(node)).ShouldNotContain("argon2", Case.Insensitive);
        (await ConfigurationTextAsync(node)).ShouldNotContain("password\"", Case.Insensitive);
    }

    [Fact]
    public async Task CFG_I_015_Identity_providers_publish_with_a_secret_that_stays_in_the_vault()
    {
        await using var node = await StartAsync("i015", new IdentityModule(), new RightsModule());
        var admin = await UserAsync(node, "chief", administrator: true);
        var editor = await EditorAsync(node);
        var provider = Guid.CreateVersion7();
        var template = UserId.New();
        const string Secret = "s3cret-of-the-client";
        string Json(string name, string more) => $$"""
            {"name":"{{name}}","kind":"oidc","mappings":[{"group":"guards","templateUserId":"{{template.Value}}"}],
             "oidc":{"issuer":"https://idp.example","clientId":"watchpoint","confidentialClient":true}{{more}}}
            """;
        async Task<IdentityProvider> LiveAsync() => (await node.Services.GetRequiredService<IIdentityProviderStore>().GetAsync(provider, Ct)).Value;
        Task<long> SecretsAsync() => node.ScalarAsync<long>("SELECT count(*) FROM wp_secrets.secrets WHERE owner_module IN ('Identity', 'Configuration') AND owner_entity IS NOT NULL", Ct);
        var before = await SecretsAsync();

        // Apply: the template and the provider that names it, in one publish. The vault holds the secret, the draft's copy is gone.
        await PublishAsync(node, admin, ("identity.provider", provider, EntryOperation.Create, Json("SSO", $$""","secret":{"$secret":"{{Secret}}"}""")),
            ("identity.user", template.Value, EntryOperation.Create, """{"login":"tpl","displayName":"Template","kind":"template"}"""));
        (await LiveAsync()).HasSecret.ShouldBeTrue();
        (await SecretsAsync()).ShouldBe(before + 1);
        (await ReadSecretAsync(node, await LiveAsync())).ShouldBe(Secret);

        // Without a new secret the old one stays, also after a restart; administrators only.
        await node.RestartAsync(Ct);
        await PublishAsync(node, admin, ("identity.provider", provider, EntryOperation.Update, Json("Site SSO", ",\"hasSecret\":false")));
        (await ReadSecretAsync(node, await LiveAsync())).ShouldBe(Secret);
        (await DraftAsync(node, editor, ("identity.provider", provider, EntryOperation.Update, Json("Mine", "")))).Problems.ShouldContain(p => p.Code == "identity.user.admin_required");

        // Conflict, and a refused publish that brings a secret: the one in use stays and the other is not left behind.
        var first = await DraftAsync(node, admin, ("identity.provider", provider, EntryOperation.Update, Json("First", "")));
        var second = await DraftAsync(node, admin, ("identity.provider", provider, EntryOperation.Update, Json("Second", "")));
        (await TryPublishAsync(node, first)).IsSuccess.ShouldBeTrue(node.Problems());
        (await TryPublishAsync(node, second)).Error.Code.Value.ShouldBe(ConfigurationErrors.PublishConflict);
        await RefuseLaterAsync(node, admin, ("identity.provider", provider, EntryOperation.Update, Json("Refused", ""","secret":{"$secret":"another"}""")));
        (await ReadSecretAsync(node, await LiveAsync())).ShouldBe(Secret);
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_secrets.secrets WHERE owner_module = 'Identity' AND owner_entity = @p", Ct, ("p", provider))).ShouldBe(1);

        // Rollback of the settings; the template a mapping names is not deleted.
        await RollbackAsync(node, admin, 3);
        (await LiveAsync()).Name.ShouldBe("Site SSO");
        (await DraftAsync(node, admin, ("identity.user", template.Value, EntryOperation.Delete, null))).Problems.ShouldContain(p => p.Code == ConfigurationErrors.ReferenceInUse);

        // Deleted: the secret goes. A rollback asks for a new one.
        await PublishAsync(node, admin, ("identity.provider", provider, EntryOperation.Delete, null));
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_secrets.secrets WHERE owner_module = 'Identity' AND owner_entity = @p", Ct, ("p", provider))).ShouldBe(0);
        var id = (await node.Services.GetRequiredService<IVersionService>().CreateRollbackDraftAsync(5, admin, restore: false, Ct)).Value;
        var back = (await node.Services.GetRequiredService<IDraftService>().GetAsync(id, admin, Ct)).Value;
        back.Problems.Select(p => p.Path + ":" + p.Code).ShouldBe(["/secret:common.value.required"]);

        (await ConfigurationTextAsync(node)).ShouldNotContain(Secret);
    }

    [Fact]
    [Trait("spec", "RGT")]
    public async Task RGT_I_009_A_rights_copy_publishes_fields_and_groups_in_its_version_and_undoes_them()
    {
        await using var node = await StartAsync("i016", new IdentityModule(), new RightsModule());
        IUserDirectory Users() => node.Services.GetRequiredService<IUserDirectory>();
        IRightsCopyService Copy() => node.Services.GetRequiredService<IRightsCopyService>();
        var admin = await UserAsync(node, "chief", administrator: true);
        var source = await UserAsync(node, "source", administrator: false);
        var target = await UserAsync(node, "target", administrator: false);
        var context = new Watchpoint.Identity.Contracts.ChangeContext(admin, "test");
        var policy = new SessionPolicy(2, TimeSpan.FromMinutes(5), TimeSpan.FromHours(8));
        (await Users().UpdateAsync(source, new UserUpdate(Language: "fr", AllowedClients: new HashSet<ClientKind> { ClientKind.Web }, SessionPolicy: policy, Mfa: MfaPolicy.Required),
            Users().Get(source).Value.Version, context, Ct)).IsSuccess.ShouldBeTrue();
        (await Users().UpdateAsync(target, new UserUpdate(Notes: "keep"), Users().Get(target).Value.Version, context, Ct)).IsSuccess.ShouldBeTrue();
        var groups = node.Services.GetRequiredService<IUserGroupService>();
        var group = (await groups.CreateAsync(LocalizedName.Of("Guards"), null, [source], [], admin, Ct)).Value.Id;
        await node.Services.GetRequiredService<IGrantStore>().ReplaceAsync(source, [new RightGrant(RightGrantId.New(), source, PermissionCode.FromTrusted("alarms.view"), GrantScope.All, null,
            GrantConstraints.None, new GrantSource.Manual(), DateTimeOffset.UtcNow, admin)], Ct);
        const CopyWhat All = CopyWhat.Grants | CopyWhat.ClientAccess | CopyWhat.SessionPolicy | CopyWhat.Language | CopyWhat.MfaPolicy | CopyWhat.GroupMemberships;
        async Task<CopyOperation> CopyAsync()
        {
            var preview = (await Copy().PreviewAsync(new CopyRequest(source, [target], [], All, CopyMode.Replace, [], CopyExclusions.Default, null), admin, Ct)).Value;
            var applied = await Copy().ApplyAsync(preview.PreviewId, admin, "copy", Ct);
            return applied.IsSuccess ? applied.Value : throw new InvalidOperationException(applied.Error.Code.Value + node.Problems());
        }

        // One version with the grants, the account and the group.
        var copy = await CopyAsync();
        copy.FieldFailures.ShouldBeNull();
        var version = (await node.Services.GetRequiredService<IVersionService>().GetAsync(copy.ConfigVersion, Ct)).Value;
        version.Entries.Select(e => e.Ref.Type).Order().ShouldBe(["identity.user", "rights.grants", "rights.userGroup"]);
        var user = Users().Get(target).Value;
        (user.Language, user.Mfa, user.SessionPolicy, user.Notes).ShouldBe(("fr", MfaPolicy.Required, policy, "keep"));
        user.AllowedClients.ShouldBe([ClientKind.Web]);
        groups.Get(group).Value.Members.ShouldBe([source, target], ignoreOrder: true);

        // Undone together; what changed otherwise since stays, a copied field that changed is a conflict.
        (await Users().UpdateAsync(target, new UserUpdate(Notes: "later"), user.Version, context, Ct)).IsSuccess.ShouldBeTrue();
        var undo = (await Copy().UndoAsync(copy.Id, admin, Ct)).Value;
        undo.Applied.Single().Fields.Select(f => f.Field).ShouldBe(copy.Applied.Single().Fields.Select(f => f.Field));
        user = Users().Get(target).Value;
        (user.Language, user.Mfa, user.SessionPolicy, user.Notes).ShouldBe(("en", MfaPolicy.Inherit, SessionPolicy.Default, "later"));
        user.AllowedClients.ShouldBeEmpty();
        groups.Get(group).Value.Members.ShouldBe([source]);
        node.Services.GetRequiredService<IGrantStore>().GetGrants(target).ShouldBeEmpty();

        copy = await CopyAsync();
        (await Users().UpdateAsync(target, new UserUpdate(Language: "ar"), Users().Get(target).Value.Version, context, Ct)).IsSuccess.ShouldBeTrue();
        (await Copy().UndoAsync(copy.Id, admin, Ct)).Error.Code.Value.ShouldBe("rights.copy.undo_conflict");
        Users().Get(target).Value.Mfa.ShouldBe(MfaPolicy.Required);
    }

    [Fact]
    public async Task CFG_I_017_The_audit_trail_says_who_published_what_on_whose_request_and_approval()
    {
        var scheduler = new ManualScheduler();
        await using var node = await StartAsync("i017", new Dictionary<string, string?> { ["Configuration:ApprovalRequiredFor:0"] = "scheduling.holidaySet" }, services => services.AddSingleton(scheduler), new AuditModule(), new SchedulingModule());
        var bob = UserId.New();
        var set = Guid.CreateVersion7();
        IDraftPublisher Publisher() => node.Services.GetRequiredService<IDraftPublisher>();

        // Asked for by Alice, approved by Bob for later; a restart in between does not forget who approved.
        var draft = await DraftAsync(node, ("scheduling.holidaySet", set, EntryOperation.Create, """{"name":{"default":"France"},"country":"FR","days":[]}"""));
        (await Publisher().PublishDraftAsync(draft.Id, _alice, draft.Version, "bank holidays", DateTimeOffset.UtcNow.AddHours(1), Ct)).Value.Status.ShouldBe(DraftStatus.AwaitingApproval);
        (await Publisher().ApproveAsync(draft.Id, bob, Ct)).Value.Status.ShouldBe(DraftStatus.Scheduled);
        await node.RestartAsync(Ct);
        await scheduler.FireAsync(Ct);

        var query = new Watchpoint.Audit.Contracts.AuditQuery(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1), ActionPrefixes: ["config."], ObjectId: set, Sort: Watchpoint.Audit.Contracts.SortDirection.Ascending);
        IReadOnlyList<Watchpoint.Audit.Contracts.AuditEntry> records = [];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TestTimeouts.Container);
        using var poll = new PeriodicTimer(TestTimeouts.PollInterval, TimeProvider.System);
        do
        {
            records = (await node.Services.GetRequiredService<Watchpoint.Audit.Contracts.IAuditQuery>().QueryAsync(query, new PageRequest(10), Ct)).Value.Items;
        }
        while (records.Count < 3 && await poll.WaitForNextTickAsync(timeout.Token));

        records.Select(r => (r.Action.Value, r.Actor.Id)).ShouldBe([("config.approvalRequested", _alice.Value), ("config.approved", bob.Value), ("config.published", _alice.Value)]);
        records.ShouldAllBe(r => r.CorrelationId == draft.Id.Value);
        var published = records[2].Details!.Value;
        published.GetProperty("version").GetInt64().ShouldBe(1);
        published.GetProperty("requestedBy").GetGuid().ShouldBe(_alice.Value);
        published.GetProperty("approvedBy").GetGuid().ShouldBe(bob.Value);

        // Undone: the draft still knows what it undoes after a restart, and the trail says so.
        var id = (await node.Services.GetRequiredService<IVersionService>().CreateRollbackDraftAsync(1, _alice, restore: false, Ct)).Value;
        await node.RestartAsync(Ct);
        var undo = (await node.Services.GetRequiredService<IDraftService>().GetAsync(id, _alice, Ct)).Value;
        undo.Rollback.ShouldBe(new DraftRollback(1, Restore: false));
        (await TryPublishAsync(node, undo)).Value.Status.ShouldBe(DraftStatus.AwaitingApproval);
        (await Publisher().ApproveAsync(id, bob, Ct)).Value.Status.ShouldBe(DraftStatus.Published);
        do
        {
            records = (await node.Services.GetRequiredService<Watchpoint.Audit.Contracts.IAuditQuery>().QueryAsync(query with { ActionPrefixes = ["config.rolledBack"] }, new PageRequest(10), Ct)).Value.Items;
        }
        while (records.Count < 1 && await poll.WaitForNextTickAsync(timeout.Token));

        records.Single().CorrelationId.ShouldBe(id.Value);
        records.Single().Details!.Value.GetProperty("undoneVersion").GetInt64().ShouldBe(1);
    }

    [Fact]
    public async Task CFG_I_030_The_audit_trail_names_the_objects_also_those_that_are_gone()
    {
        await using var node = await StartAsync("i030", new AuditModule(), new SchedulingModule());
        var (kept, gone) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        const string Type = "scheduling.holidaySet";
        await PublishAsync(node, (Type, kept, EntryOperation.Create, """{"name":{"default":"France","translations":{"fr":"Jours fériés"}},"days":[]}"""),
            (Type, gone, EntryOperation.Create, """{"name":{"default":"Spain"},"days":[]}"""));
        await PublishAsync(node, (Type, gone, EntryOperation.Update, """{"name":{"default":"Iberia"},"days":[]}"""));
        await PublishAsync(node, (Type, gone, EntryOperation.Delete, null));

        var now = DateTimeOffset.UtcNow;
        var query = new Watchpoint.Audit.Contracts.AuditQuery(now.AddHours(-1), now.AddHours(1), ActionPrefixes: ["config.published"], Sort: Watchpoint.Audit.Contracts.SortDirection.Ascending)
        {
            Reader = new Watchpoint.Audit.Contracts.AuditReader(_alice.Value, "fr"),
        };
        IReadOnlyList<Watchpoint.Audit.Contracts.AuditEntry> records = [];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TestTimeouts.Container);
        using var poll = new PeriodicTimer(TestTimeouts.PollInterval, TimeProvider.System);
        do
        {
            records = (await node.Services.GetRequiredService<Watchpoint.Audit.Contracts.IAuditQuery>().QueryAsync(query, new PageRequest(10), Ct)).Value.Items;
        }
        while (records.Count < 3 && await poll.WaitForNextTickAsync(timeout.Token));

        records.Count.ShouldBe(3);
        records[0].Objects.Select(o => (o.Id, o.Label, o.Deleted)).ShouldBe([(kept, "Jours fériés", false), (gone, "Iberia", true)], ignoreOrder: true);
        records[2].Objects.Select(o => (o.Id, o.Label, o.Deleted)).ShouldBe([(gone, "Iberia", true)]);
    }

    [Fact]
    public async Task CFG_I_022_Every_node_has_in_force_what_another_one_changed()
    {
        await using var a = await StartAsync("i022", [], services => services.AddSingleton<IWorkOwnership, RightsIntegrationTests.Clustered>(),
            new StateModule(), new HistoryModule(), new SchedulingModule(), new EventsModule(), new IdentityModule(), new RightsModule(), new AlarmsModule(), new NotificationsModule(),
            new CommandsModule(), new AuditModule(), new FilesModule(), new MaintenanceModule(), new ReportsModule());
        var admin = await UserAsync(a, "chief", administrator: true);
        var guard = await UserAsync(a, "guard", administrator: false);
        await using var b = await a.StartAnotherAsync(Ct);
        T On<T>(ConnectionNode node)
            where T : notnull => node.Services.GetRequiredService<T>();
        async Task KnownOnBAsync(Func<bool> known, string what) => await Eventually.UntilAsync(known, TimeSpan.FromSeconds(30), what, ct: Ct);
        On<IConfigurationRevisions>(b).HasOtherNodes.ShouldBeTrue();
        var monday = new DateTimeOffset(2026, 7, 13, 10, 0, 0, TimeSpan.Zero);
        var office = Guid.CreateVersion7();
        string Office(string end) => $$"""{"key":"office","name":{"default":"Office"},"timeZone":"UTC","weekly":{"monday":[{"start":"08:00","end":"{{end}}"}] } }""";
        var rule = new AlarmRule
        {
            Id = AlarmRuleId.New(),
            Key = "it.two.forced",
            Name = LocalizedName.Of("Forced door"),
            Scope = new RuleScope { TypeKeys = ["ac.door"] },
            Trigger = new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.OnEvent(["doorPosition.closedAgain"])),
            Priority = 300,
            Lifecycle = new LifecyclePolicy(),
            ActiveCalendar = "office",
        };

        async Task<HistoryMode> ModeOnBAsync()
        {
            // As the writer does before each batch of properties: it reads the policies again only when it was told to, or after a time.
            var policies = On<PolicyResolver>(b);
            await policies.RefreshAsync(Ct);
            return policies.Resolve(DeviceId.New(), new TypeRef(TypeId.FromTrusted("ac.door"), SemVersion.Parse("1.0.0").Value), "temperature.value").Mode;
        }

        (await ModeOnBAsync()).ShouldNotBe(HistoryMode.None);

        // Published on A, in force on B: one publish that touches several modules, and a rule that names a calendar B has not heard of.
        await PublishAsync(a, admin, ("scheduling.calendar", office, EntryOperation.Create, Office("18:00")),
            (AlarmDocuments.RuleType, rule.Id.Value, EntryOperation.Create, AlarmDocuments.Of(rule).Content.GetRawText()),
            ("history.policyOverride", Guid.CreateVersion7(), EntryOperation.Create, """{"scope":"type","typeId":"ac.door","path":"temperature.value","mode":"none"}"""));
        await KnownOnBAsync(() => Calendars(b).IsActive("office", monday), "the calendar");
        await KnownOnBAsync(() => On<RuleSet>(b).Index.Rules.Any(r => r.Rule.Id == rule.Id), "the rule");
        await Eventually.UntilAsync(async () => await ModeOnBAsync() == HistoryMode.None, TimeSpan.FromSeconds(30), "the history policy", ct: Ct);

        // Changed directly on A: a user account, what a user set for their own notifications, the priority bands.
        var disabled = await On<IUserDirectory>(a).UpdateAsync(guard, new UserUpdate(Enabled: false), On<IUserDirectory>(a).Get(guard).Value.Version, new Watchpoint.Identity.Contracts.ChangeContext(admin, "test"), Ct);
        disabled.IsSuccess.ShouldBeTrue();
        await KnownOnBAsync(() => !On<IUserDirectory>(b).Get(guard).Value.Enabled, "the disabled user");
        await On<Watchpoint.Notifications.Internal.Storage.NotificationConfigStore>(a).SaveUserSettingsAsync(guard, new Watchpoint.Notifications.Internal.UserNotificationSettings("office"), Ct);
        await Eventually.UntilAsync(async () => (await On<Watchpoint.Notifications.Internal.Storage.NotificationConfigStore>(b).GetAsync(Ct)).SettingsOf(guard).QuietCalendar == "office",
            TimeSpan.FromSeconds(30), "the notification settings", ct: Ct);

        // A report template.
        (await On<TemplateStore>(b).GetAsync(Ct)).ShouldNotContainKey("it.two");
        await ExecuteAsync(a, $$"""
            INSERT INTO wp_reports.templates (id, key, document, row_version)
            VALUES ('{{Guid.CreateVersion7()}}', 'it.two', '{{JsonSerializer.Serialize(TemplateStore.Standard[0] with { Key = "it.two" }, ReportJson.Template).Replace("'", "''", StringComparison.Ordinal)}}', 1)
            """);
        await Eventually.UntilAsync(async () => (await On<TemplateStore>(b).GetAsync(Ct)).ContainsKey("it.two"), TimeSpan.FromSeconds(30), "the report template", ct: Ct);

        // A deletes the calendar's user and then the calendar; B, which just published something else, does not hold on to either.
        await PublishAsync(b, admin, ("scheduling.calendar", office, EntryOperation.Update, Office("20:00")));
        await KnownOnBAsync(() => Calendars(a).IsActive("office", monday.AddHours(9)), "the calendar changed on B");
        await PublishAsync(a, admin, (AlarmDocuments.RuleType, rule.Id.Value, EntryOperation.Delete, null));
        await PublishAsync(a, admin, ("scheduling.calendar", office, EntryOperation.Delete, null));
        await KnownOnBAsync(() => !Calendars(b).Get("office").IsSuccess && On<RuleSet>(b).Index.Rules.All(r => r.Rule.Id != rule.Id), "both are gone");
        On<IConfigurationRevisions>(b).Behind.ShouldBeEmpty();
    }

    [Fact]
    public async Task CFG_I_023_Two_nodes_that_publish_the_same_object_at_once_lose_nothing()
    {
        await using var a = await StartAsync("i023", [], services => services.AddSingleton<IWorkOwnership, RightsIntegrationTests.Clustered>(), new SchedulingModule());
        await using var b = await a.StartAnotherAsync(Ct);
        var office = Guid.CreateVersion7();
        string Office(string key, int end) => $$"""{"key":"{{key}}","name":{"default":"Office"},"timeZone":"UTC","weekly":{"monday":[{"start":"08:00","end":"{{end}}:00"}] } }""";
        await PublishAsync(a, ("scheduling.calendar", office, EntryOperation.Create, Office("office", 12)));

        // B publishes at once what is based on it: its publish reads first what A has just written.
        await PublishAsync(b, ("scheduling.calendar", Guid.CreateVersion7(), EntryOperation.Create, Office("night", 22)));
        Calendars(b).Get("office").IsSuccess.ShouldBeTrue("the publish brought its node up to date");

        for (var round = 13; round < 18; round++)
        {
            var end = round;
            var drafts = await Task.WhenAll(new[] { a, b }.Select(async (node, n) =>
            {
                await Eventually.UntilAsync(() => Calendars(node).Get("office").Value.Version == end - 12, TimeSpan.FromSeconds(30), "round " + end, ct: Ct);
                return (Node: node, Draft: await DraftAsync(node, ("scheduling.calendar", office, EntryOperation.Update, Office("office", end + n))));
            }));

            var results = await Task.WhenAll(drafts.Select(d => TryPublishAsync(d.Node, d.Draft)));

            results.Count(r => r.IsSuccess).ShouldBe(1, a.Problems() + b.Problems());
            results.Single(r => !r.IsSuccess).Error.Code.Value.ShouldBe(ConfigurationErrors.PublishConflict);
            (await a.ScalarAsync<long>("SELECT row_version FROM wp_scheduling.calendars WHERE id = @id", Ct, ("id", office))).ShouldBe(end - 11);
        }
    }

    [Fact]
    public async Task CFG_I_025_Two_nodes_that_write_the_same_thing_at_once_without_a_publish_lose_nothing()
    {
        await using var a = await StartAsync("i025", [], services => services.AddSingleton<IWorkOwnership, RightsIntegrationTests.Clustered>(),
            new StateModule(), new HistoryModule(), new SchedulingModule(), new EventsModule(), new IdentityModule(), new RightsModule(), new AlarmsModule(), new FilesModule(), new NotificationsModule(),
            new CommandsModule(), new AuditModule());
        await using var b = await a.StartAnotherAsync(Ct);
        T On<T>(ConnectionNode node)
            where T : notnull => node.Services.GetRequiredService<T>();

        // Both at once: what each answers, A first.
        async Task<Result<T>[]> BothAsync<T>(Func<ConnectionNode, string, Task<Result<T>>> write) => await Task.WhenAll(Task.Run(() => write(a, "a"), Ct), Task.Run(() => write(b, "b"), Ct));
        void OneRefused<T>(Result<T>[] results, long expected)
        {
            results.Count(r => r.IsSuccess).ShouldBe(1, a.Problems() + b.Problems());
            var refusal = results.Single(r => !r.IsSuccess).Error;
            (refusal.Code, refusal.Args["actual"]).ShouldBe((CommonErrorCodes.VersionConflict, (expected + 1).ToString(CultureInfo.InvariantCulture)), "it says which version is in force");
        }

        var actor = UserId.New();
        var contact = ContactId.New();
        var created = (await On<AlarmRuleService>(a).SaveAsync(new AlarmRule
        {
            Id = AlarmRuleId.New(),
            Key = "it.both",
            Name = LocalizedName.Of("Forced door"),
            Scope = new RuleScope { TypeKeys = ["ac.door"] },
            Trigger = new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.OnEvent(["doorPosition.closedAgain"])),
            Priority = 300,
            Lifecycle = new LifecyclePolicy(),
        }, create: true, Ct)).Value;

        // B has not read it yet: its write reads it first.
        (await On<AlarmRuleService>(b).SaveAsync(created with { Priority = 301 }, create: false, 1, Ct)).Value.Version.ShouldBe(2);

        (await On<ContactService>(a).SaveAsync(contact, Contact("first"), null, actor, Ct)).Value.Version.ShouldBe(1);
        const int Rounds = 6;
        for (var round = 0; round < Rounds; round++)
        {
            // Made on the same version: one of the two gets it back.
            var version = 2L + (3 * round);
            OneRefused(await BothAsync((node, _) => On<AlarmRuleService>(node).SaveAsync(created with { Priority = 400 + round }, create: false, version, Ct)), version);
            var bands = round;
            OneRefused(await BothAsync((node, name) => On<AlarmSettings>(node).SaveBandsAsync([new PriorityBand(name, 1, 1000)], bands, Ct)), bands);
            OneRefused(await BothAsync((node, name) => On<ContactService>(node).SaveAsync(contact, Contact(name), round + 1, actor, Ct)), round + 1);

            // Without a version: both count, one after the other.
            var both = await BothAsync((node, name) => On<AlarmRuleService>(node).SaveAsync(created with { Priority = name == "a" ? 500 : 501 }, create: false, Ct));
            both.Select(r => r.Value.Version).Order().ShouldBe([version + 2, version + 3]);

            // A procedure is deleted while a rule starts to use it: never both.
            var procedure = (await On<ProcedureService>(a).SaveAsync(new Procedure(default, LocalizedName.Of("Look"),
                [new ProcedureStep("look", ProcedureStepKind.Instruction, LocalizedName.Of("Look"), false)], 0), create: true, Ct)).Value;
            var used = Task.Run(() => On<AlarmRuleService>(b).SaveAsync(created with { Key = "it.uses." + round, Procedure = procedure.Id }, create: true, Ct), Ct);
            var deleted = Task.Run(() => On<ProcedureService>(a).DeleteAsync(procedure.Id, On<AlarmRuleService>(a).UsingProcedure, Ct), Ct);
            ((await used).IsSuccess, (await deleted).IsSuccess).ShouldBeOneOf((true, false), (false, true));
        }

        // The states of the templates are one document: each node dismisses one, and both stay dismissed on both.
        var templates = On<AlarmRuleService>(a).List().Where(r => r.TemplateKey is not null).Take(2).ToList();
        templates.Count.ShouldBe(2);
        (await Task.WhenAll(Task.Run(() => On<AlarmRuleService>(a).DeleteAsync(templates[0].Id, Ct), Ct), Task.Run(() => On<AlarmRuleService>(b).DeleteAsync(templates[1].Id, Ct), Ct)))
            .ShouldAllBe(r => r.IsSuccess);

        foreach (var node in new[] { a, b })
        {
            await Eventually.UntilAsync(() => On<AlarmRuleService>(node).Get(created.Id).Value.Version == 2 + (3 * Rounds) && On<PriorityBands>(node).Version == Rounds
                && templates.All(t => !On<AlarmRuleService>(node).Get(t.Id).IsSuccess), TimeSpan.FromSeconds(30), "both know everything", ct: Ct);
            var states = await On<TemplateStates>(node).GetAsync(Ct);
            templates.ShouldAllBe(t => states[t.TemplateKey!].Dismissed);
            (await On<ContactService>(node).GetAsync(contact, Ct)).Value.Version.ShouldBe(Rounds + 1);
        }

        string RuleOn(ConnectionNode node) => AlarmDocuments.Of(On<AlarmRuleService>(node).Get(created.Id).Value).Content.GetRawText();
        RuleOn(b).ShouldBe(RuleOn(a));
        On<PriorityBands>(b).Bands.ShouldBe(On<PriorityBands>(a).Bands);

        static ContactDocument Contact(string name) => new(name, "it@example.org", null, "en", null, [ChannelKind.Email], null);
    }

    [Fact]
    public async Task CFG_I_026_A_publish_and_a_direct_write_of_the_registry_on_another_node_lose_nothing()
    {
        await using var a = await StartAsync("i026", [], services => services.AddSingleton<IWorkOwnership, RightsIntegrationTests.Clustered>());
        await using var b = await a.StartAnotherAsync(Ct);
        var lobby = LocationId.New();
        var context = new Watchpoint.Registry.Contracts.ChangeContext(null, "test");
        Task<Result> WriteAsync(params Location[] places) => a.Services.GetRequiredService<IRegistryWriter>()
            .ApplyAsync(new RegistryChangeBatch([.. places.Select(p => new RegistryChange.UpsertLocation(p))]), context, Ct);
        Location Place(LocationId id, LocationId parent, string name, long version = 0) =>
            new(id, parent, LocalizedName.Of(name), LocationKind.Zone, "", 0, null, null, null, 0, version);
        string Json(string name, LocationId parent) => $$"""{"name":{"default":"{{name}}"},"kind":"zone","parentId":"{{parent.Value}}"}""";

        // B publishes at once below what A has just written.
        (await WriteAsync(Place(lobby, a.Root, "Lobby"))).IsSuccess.ShouldBeTrue();
        await PublishAsync(b, ("registry.location", Guid.CreateVersion7(), EntryOperation.Create, Json("Desk", lobby)));
        b.Registry.GetLocation(lobby).IsSuccess.ShouldBeTrue("the publish brought its node up to date");

        for (var round = 0; round < 6; round++)
        {
            // At the same time: a publish on B of the place, and on A a write of the same place and of others.
            await b.Services.GetRequiredService<IRegistryCatchUp>().CatchUpAsync(Ct);
            var before = b.Registry.GetLocation(lobby).Value.Version;
            var draft = await DraftAsync(b, ("registry.location", lobby.Value, EntryOperation.Update, Json("Published " + round, a.Root)));
            await a.Services.GetRequiredService<IRegistryCatchUp>().CatchUpAsync(Ct);
            var other = LocationId.New();
            var publish = TryPublishAsync(b, draft);
            var write = WriteAsync(Place(lobby, a.Root, "Written " + round, before));
            var unrelated = WriteAsync(Place(other, a.Root, "Other " + round));

            var published = await publish;
            var written = await write;
            (await unrelated).IsSuccess.ShouldBeTrue();
            new[] { published.IsSuccess, written.IsSuccess }.Count(ok => ok).ShouldBe(1, a.Problems() + b.Problems());
            if (!published.IsSuccess)
            {
                published.Error.Code.Value.ShouldBe(ConfigurationErrors.PublishConflict);
            }

            (await a.ScalarAsync<long>("SELECT row_version FROM wp_registry.locations WHERE id = @id", Ct, ("id", lobby.Value))).ShouldBe(before + 1);
            foreach (var node in new[] { a, b })
            {
                await node.Services.GetRequiredService<IRegistryCatchUp>().CatchUpAsync(Ct);
                node.Registry.GetLocation(lobby).Value.Name.Default.ShouldBe((published.IsSuccess ? "Published " : "Written ") + round);
                node.Registry.GetLocation(other).IsSuccess.ShouldBeTrue();
            }
        }
    }

    private const string UserPassword = "ValidPassword123!";

    private static async Task<UserId> UserAsync(ConnectionNode node, string login, bool administrator) =>
        (await node.Services.GetRequiredService<IUserDirectory>().CreateAsync(new NewUser(login, login, Administrator: administrator), UserPassword, new Watchpoint.Identity.Contracts.ChangeContext(null, "test"), Ct)).Value;

    /// <summary>Somebody who may edit and publish accounts, and is not an administrator.</summary>
    private static async Task<UserId> EditorAsync(ConnectionNode node)
    {
        var editor = await UserAsync(node, "editor", administrator: false);
        await node.Services.GetRequiredService<IGrantStore>().ReplaceAsync(editor, [.. _editorPermissions.Select(p =>
            new RightGrant(RightGrantId.New(), editor, PermissionCode.FromTrusted(p), GrantScope.All, null, GrantConstraints.None, new GrantSource.Manual(), DateTimeOffset.UtcNow, editor))], Ct);
        return editor;
    }

    private static Task<Result<SignInOutcome>> SignInAsync(ConnectionNode node, string login, ClientKind client = ClientKind.Web) => node.Services.GetRequiredService<IAuthenticationService>()
        .SignInLocalAsync(new SignInRequest(login, UserPassword, new ClientContext(client, login)), Ct);

    private static async Task<string> ReadSecretAsync(ConnectionNode node, IdentityProvider provider) =>
        (await node.Services.GetRequiredService<Watchpoint.Identity.Internal.Providers.IdentityProviderStore>().UseSecretAsync(provider, "test", s => s, Ct)).Value;

    /// <summary>Everything drafts and versions store, as text.</summary>
    private static async Task<string> ConfigurationTextAsync(ConnectionNode node) => await node.ScalarAsync<string>("""
        SELECT concat((SELECT string_agg(t::text, ' ') FROM wp_config.drafts t), (SELECT string_agg(t::text, ' ') FROM wp_config.draft_entries t),
                      (SELECT string_agg(t::text, ' ') FROM wp_config.versions t), (SELECT string_agg(t::text, ' ') FROM wp_config.version_entries t))
        """, Ct) ?? string.Empty;

    private static async Task HistoryReadyAsync(ConnectionNode node)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TestTimeouts.Container);
        using var poll = new PeriodicTimer(TestTimeouts.PollInterval, TimeProvider.System);
        while (await node.ScalarAsync<string>("SELECT to_regclass('wp_history.settings')::text", timeout.Token) is null)
        {
            await poll.WaitForNextTickAsync(timeout.Token);
        }
    }

    private static async Task ExecuteAsync(ConnectionNode node, string sql)
    {
        await using var connection = new NpgsqlConnection(node.Database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static ICalendarService Calendars(ConnectionNode node) => node.Services.GetRequiredService<ICalendarService>();

    private Task<ConnectionNode> StartAsync(string name, params Watchpoint.Hosting.IWatchpointModule[] modules) => StartAsync(name, [], null, modules);

    private Task<ConnectionNode> StartAsync(string name, Dictionary<string, string?> settings, Action<IServiceCollection>? configure, params Watchpoint.Hosting.IWatchpointModule[] modules) =>
        ConnectionNode.StartAsync(postgres, "cfgmod-" + name, new NodeOptions([.. modules, new ConfigurationModule()], settings, services =>
        {
            services.TryAddSingleton<IConfigurationAuthorizer, AllowAll>();
            services.AddSingleton<IConfigApplier, RefusingApplier>();
            configure?.Invoke(services);
        }, services =>
        {
            if (services.FirstOrDefault(d => d.ServiceType == typeof(ManualScheduler))?.ImplementationInstance is ManualScheduler manual)
            {
                services.AddSingleton<IConfigScheduler>(manual); // after the host's own
            }

            if (modules.Any(m => m is IdentityModule))
            {
                // The test API's stand-ins have no sessions: these nodes sign users in and end their sessions.
                services.AddSingleton<ISessionRegistry>(sp => sp.GetRequiredService<Watchpoint.Identity.Internal.Sessions.SessionRegistry>());
                services.AddSingleton<ITokenService, Watchpoint.Identity.Internal.Tokens.JwtTokenService>();
            }
        }), Ct);

    private static Task<Draft> DraftAsync(ConnectionNode node, params (string Type, Guid Id, EntryOperation Operation, string? Json)[] entries) =>
        DraftAsync(node, _alice, entries);

    private static async Task<Draft> DraftAsync(ConnectionNode node, UserId owner, params (string Type, Guid Id, EntryOperation Operation, string? Json)[] entries)
    {
        var drafts = node.Services.GetRequiredService<IDraftService>();
        var types = node.Services.GetRequiredService<IConfigObjectTypeRegistry>();
        var draft = (await drafts.CreateAsync(LocalizedName.Of("Test"), owner, Ct)).Value;
        foreach (var (type, id, operation, json) in entries)
        {
            var live = operation == EntryOperation.Create ? null : await types.Find(type)!.LoadAsync(id, Ct);
            var content = json is null ? (JsonElement?)null : JsonDocument.Parse(json).RootElement.Clone();
            var result = await drafts.SetEntryAsync(draft.Id, owner, draft.Version, new EntryRequest(new ConfigObjectRef(type, id), operation, live?.Version, content), Ct);
            result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value);
            draft = result.Value.Draft;
        }

        return draft;
    }

    private static Task<Result<PublishOutcome>> TryPublishAsync(ConnectionNode node, Draft draft) =>
        node.Services.GetRequiredService<IDraftPublisher>().PublishDraftAsync(draft.Id, draft.Owner, draft.Version, null, null, Ct);

    private static Task PublishAsync(ConnectionNode node, params (string Type, Guid Id, EntryOperation Operation, string? Json)[] entries) =>
        PublishAsync(node, _alice, entries);

    private static async Task PublishAsync(ConnectionNode node, UserId owner, params (string Type, Guid Id, EntryOperation Operation, string? Json)[] entries)
    {
        var draft = await DraftAsync(node, owner, entries);
        var result = await TryPublishAsync(node, draft);
        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value + " " + string.Join("; ", draft.Problems.Select(p => p.Code + " " + p.Path)) + Environment.NewLine + node.Problems());
    }

    private static Task RollbackAsync(ConnectionNode node, long version) => RollbackAsync(node, _alice, version);

    private static async Task RollbackAsync(ConnectionNode node, UserId owner, long version)
    {
        var id = (await node.Services.GetRequiredService<IVersionService>().CreateRollbackDraftAsync(version, owner, restore: false, Ct)).Value;
        var draft = (await node.Services.GetRequiredService<IDraftService>().GetAsync(id, owner, Ct)).Value;
        var result = await TryPublishAsync(node, draft);
        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value + Environment.NewLine + node.Problems());
    }

    private static Task RefuseLaterAsync(ConnectionNode node, params (string Type, Guid Id, EntryOperation Operation, string? Json)[] entries) =>
        RefuseLaterAsync(node, _alice, entries);

    /// <summary>Publishes the entries with one of a module that applies after every other one and refuses.</summary>
    private static async Task RefuseLaterAsync(ConnectionNode node, UserId owner, params (string Type, Guid Id, EntryOperation Operation, string? Json)[] entries)
    {
        var types = node.Services.GetRequiredService<IConfigObjectTypeRegistry>();
        if (types.Find(RefusingType.Name) is null)
        {
            types.Register(new RefusingType());
        }

        var versions = await node.ScalarAsync<long>("SELECT count(*) FROM wp_config.versions", Ct);
        var draft = await DraftAsync(node, owner, [.. entries, (RefusingType.Name, Guid.CreateVersion7(), EntryOperation.Create, "{}")]);
        draft.Problems.Where(p => p.Severity == ProblemSeverity.Error).ShouldBeEmpty();

        var result = await TryPublishAsync(node, draft);

        result.Error.Code.Value.ShouldBe(ConfigurationErrors.EntryInvalid);
        (await node.Services.GetRequiredService<IDraftService>().GetAsync(draft.Id, owner, Ct)).Value.Status.ShouldBe(DraftStatus.Open);
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_config.versions", Ct)).ShouldBe(versions);
    }

    private sealed class AllowAll : IConfigurationAuthorizer
    {
        public ValueTask<bool> IsAllowedAsync(UserId user, PermissionCode permission, ConfigObjectRef? scope, CancellationToken ct) => ValueTask.FromResult(true);
    }

    /// <summary>Scheduled publishes whose time comes when the test says so, not while the node restarts.</summary>
    private sealed class ManualScheduler : IConfigScheduler
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Func<CancellationToken, ValueTask>> _pending = new(StringComparer.Ordinal);

        public IDisposable At(string key, DateTimeOffset instant, Func<CancellationToken, ValueTask> callback)
        {
            _pending[key] = callback;
            return new Handle();
        }

        public ValueTask FireAsync(CancellationToken ct) => _pending.Values.Single()(ct);

        private sealed class Handle : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    private sealed class RefusingType : IConfigurableObjectType
    {
        public const string Name = "test.refusing";

        public string Type => Name;

        public string Module => "Test";

        public JsonElement? Schema => null;

        public bool SupportsSoftLock => false;

        public bool Tabular => false;

        public PermissionCode PermissionFor(ConfigAccess access) => PermissionCode.FromTrusted("config.publish");

        public Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct) => Task.FromResult<ConfigDocument?>(null);

        public async IAsyncEnumerable<ConfigDocument> ListAsync(ConfigListQuery query, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<Problem>>([]);

        public IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content) => [];
    }

    private sealed class RefusingApplier : IConfigApplier
    {
        public string Module => "Test";

        public Task<Result<IReadOnlyList<AppliedEntry>>> PrepareApplyAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection, DbTransaction transaction,
            ConfigApplyContext context, CancellationToken ct) =>
            Task.FromResult<Result<IReadOnlyList<AppliedEntry>>>(Error.Create(ErrorKind.Validation, ConfigurationErrors.EntryInvalid, ("reason", "refused")));

        public ValueTask CompleteApplyAsync(IReadOnlyList<AppliedEntry> applied, ConfigApplyContext context, CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask ReloadAsync(IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct) => ValueTask.CompletedTask;
    }
}
