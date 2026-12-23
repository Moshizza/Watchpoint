using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Configuration;
using Watchpoint.Configuration.Contracts;
using Watchpoint.History.Internal.Configuration;
using Watchpoint.History.Internal.Policies;
using Watchpoint.Host.Modules;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.IntegrationTests.Rights;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Rights.Contracts;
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
public sealed class ModuleConfigIntegrationTests(PostgresContainerFixture postgres)
{
    private static readonly UserId _alice = UserId.From(Guid.Parse("0a000000-0000-0000-0000-00000000a11c"));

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

        result.Error.Code.Value.ShouldBe(ConfigurationErrors.PublishFailed);
        result.Error.Args["reason"].ShouldBe(ConfigurationErrors.EntryInvalid);
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_config.versions", Ct)).ShouldBe(versions);
    }

    private sealed class AllowAll : IConfigurationAuthorizer
    {
        public ValueTask<bool> IsAllowedAsync(UserId user, PermissionCode permission, ConfigObjectRef? scope, CancellationToken ct) => ValueTask.FromResult(true);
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
