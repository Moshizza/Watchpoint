using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Configuration.Adapters;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Time;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Internal.Enforcement;
using Watchpoint.Licensing.Internal.UsageCalculation;
using Watchpoint.Licensing.Tests.Internal.Activation;
using Watchpoint.Licensing.Tests.Internal.UsageCalculation;
using Watchpoint.Licensing.Tests.Internal.Validation;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Enforcement;

/// <summary>A site with no licence and no trial is restricted; the importing tests give it one.</summary>
public sealed class GateTests : IDisposable
{
    private readonly ImportHarness _node = new();
    private readonly FakeLicenceClassResolver _classes = new();
    private readonly View _view = new();
    private readonly LicenceGuard _guard;
    private readonly PublishGuard _publish;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public GateTests()
    {
        _classes.Classes[new TypeRef(TypeId.FromTrusted("core.door"), new SemVersion(1, 0, 0))] = LicenceClass.Full;
        _guard = new LicenceGuard(_node.Validator);
        var usage = new UsageCalculator(new FakeRegistryReader(), _classes, new FakeSessionRegistry(), new FakeMobileUserSightings(),
            new FakeRemoteHostsSource(), new FakeFeatureUsageSource(), _node.Time);
        _publish = new PublishGuard(_guard, usage, _classes, () => null);
    }

    public void Dispose() => _node.Dispose();

    private Task<LicenceStatus> RestrictAsync() => _node.Validator.ValidateAsync(Ct);

    private async Task<IReadOnlyList<Problem>> PublishAsync(string type, EntryOperation operation, string? live, string? next)
    {
        var reference = new ConfigObjectRef(type, Guid.CreateVersion7());
        if (live is not null)
        {
            _view.Live[reference] = new ConfigDocument(reference, 1, Json(live));
        }

        var entry = new DraftEntry(Guid.CreateVersion7(), reference, operation, live is null ? null : 1, next is null ? null : Json(next), _node.Time.GetUtcNow());
        return await _publish.ProjectAsync([entry], _view, Ct);
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private const string Rule = """{"enabled":true,"priority":1,"actions":[{"type":"notify","parameters":{"channels":["a"],"recipients":["x"]}}],"escalation":[{"after":"1m","notifyGroups":["g"]}]}""";

    public static TheoryData<string, string, string?, string?> Open => new()
    {
        { "registry.device", "delete", """{"enabled":true}""", null },

        // Switched off for a repair, and on again afterwards.
        { "registry.device", "update", """{"enabled":false}""", """{"enabled":true}""" },
        { "registry.device", "update", """{"enabled":true,"maintenance":true}""", """{"enabled":true,"maintenance":false}""" },
        { "alarms.rule", "update", Rule.Replace("\"enabled\":true", "\"enabled\":false", StringComparison.Ordinal), Rule },
        { "alarms.rule", "delete", Rule, null },
        { "registry.location", "update", """{"name":"a","enabled":true}""", """{"name":"a","enabled":false}""" },
        { "alarms.rule", "update", Rule, Rule.Replace("\"enabled\":true", "\"enabled\":false", StringComparison.Ordinal) },
        { "alarms.rule", "update", Rule, Rule.Replace("\"x\"", "\"on-call\"", StringComparison.Ordinal).Replace("\"g\"", "\"h\"", StringComparison.Ordinal) },
        { "integrations.connection", "update", """{"settings":{"host":"a"}}""", """{"settings":{"host":"b"}}""" },
        { "identity.user", "create", null, """{"login":"a"}""" },
        { "identity.user", "update", """{"enabled":true}""", """{"enabled":true,"administrator":false}""" },
        { "rights.grants", "update", """{"grants":[]}""", """{"grants":[1]}""" },
        { "notifications.contact", "update", """{"address":"a"}""", """{"address":"b"}""" },
        { "scheduling.calendar", "create", null, """{"name":"a"}""" },
        { "history.settings", "update", """{"days":1}""", """{"days":2}""" },
    };

    [Theory]
    [MemberData(nameof(Open), DisableDiscoveryEnumeration = true)]
    public async Task LIC_U_071_Restricted_publishes_what_keeps_the_site_secure_reachable_and_recoverable(string type, string operation, string? live, string? next)
    {
        await RestrictAsync();

        (await PublishAsync(type, Enum.Parse<EntryOperation>(operation, ignoreCase: true), live, next)).ShouldBeEmpty();
    }

    public static TheoryData<string, string, string?, string?> Refused => new()
    {
        { "registry.location", "create", null, """{"name":"a"}""" },
        { "integrations.connection", "create", null, """{"name":"a"}""" },
        { "alarms.rule", "update", Rule, Rule.Replace("\"priority\":1", "\"priority\":2", StringComparison.Ordinal) },
        { "alarms.rule", "update", Rule, Rule.Replace("[\"a\"]", "[\"b\"]", StringComparison.Ordinal) },
        { "registry.location", "update", """{"name":"a","enabled":true}""", """{"name":"b","enabled":false}""" },
        { "registry.device", "update", """{"enabled":false,"name":"a"}""", """{"enabled":true,"name":"b"}""" },
        { "registry.location", "update", """{"enabled":false}""", """{"enabled":true}""" },
        { "automations.automation", "update", """{"enabled":true,"name":"a"}""", """{"enabled":true,"name":"b"}""" },
    };

    [Theory]
    [MemberData(nameof(Refused), DisableDiscoveryEnumeration = true)]
    public async Task LIC_U_120_Restricted_refuses_anything_new_or_changed(string type, string operation, string? live, string? next)
    {
        await RestrictAsync();

        var problems = await PublishAsync(type, Enum.Parse<EntryOperation>(operation, ignoreCase: true), live, next);

        problems.ShouldHaveSingleItem().Code.ShouldBe(ConfigurationErrors.LicenceRestricted);
    }

    [Fact]
    public async Task LIC_U_121_A_licence_that_is_not_known_restricts_nothing_and_lifts_no_restriction()
    {
        // Not evaluated yet.
        (await PublishAsync("registry.location", EntryOperation.Create, null, """{"name":"a"}""")).ShouldBeEmpty();
        new ConnectionGuard(_guard, () => []).Admit(Package("standard", "salto"), "s").IsSuccess.ShouldBeTrue();

        // Evaluated, then the database goes away.
        await RestrictAsync();
        _guard.Closed.ShouldBeTrue();
        _node.Database.Dispose();
        await Should.ThrowAsync<Exception>(() => _node.Validator.ValidateAsync(Ct));

        _guard.Closed.ShouldBeTrue();
    }

    [Fact]
    public async Task LIC_U_122_Over_the_quota_only_a_draft_that_raises_the_count_is_refused()
    {
        (await _node.Importer.ImportAsync(LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(quotasJson: """{"deviceUnits":0}""")), UserId.New(), Ct))
            .IsSuccess.ShouldBeTrue();
        const string off = """{"type":"core.door@1.0.0","enabled":false}""";
        const string on = """{"type":"core.door@1.0.0","enabled":true}""";

        (await PublishAsync("registry.device", EntryOperation.Update, on, off)).ShouldBeEmpty();
        (await PublishAsync("registry.device", EntryOperation.Update, on, """{"type":"core.door@1.0.0","enabled":true,"name":"b"}""")).ShouldBeEmpty();
        var more = await PublishAsync("registry.device", EntryOperation.Update, off, on);

        more.ShouldHaveSingleItem().Code.ShouldBe(ConfigurationErrors.LicenceQuotaExceeded);
    }

    [Fact]
    public async Task LIC_U_218_A_publish_counts_what_the_database_has_when_that_is_more()
    {
        (await _node.Importer.ImportAsync(LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(quotasJson: """{"deviceUnits":2}""")), UserId.New(), Ct))
            .IsSuccess.ShouldBeTrue();
        await _node.Validator.ValidateAsync(Ct);
        var registry = new FakeRegistryReader();
        var stored = new FakeDeviceCounts(registry, new TypeRef(TypeId.FromTrusted("core.door"), new SemVersion(1, 0, 0)));
        var usage = new UsageCalculator(registry, _classes, new FakeSessionRegistry(), new FakeMobileUserSightings(), new FakeRemoteHostsSource(),
            new FakeFeatureUsageSource(), _node.Time);
        var publish = new PublishGuard(_guard, usage, _classes, () => null, new SecondCount(stored, _classes));
        var reference = new ConfigObjectRef("registry.device", Guid.CreateVersion7());
        var entry = new DraftEntry(Guid.CreateVersion7(), reference, EntryOperation.Create, null, Json("""{"type":"core.door@1.0.0","enabled":true}"""), _node.Time.GetUtcNow());

        stored.More = 1;
        (await publish.ProjectAsync([entry], _view, Ct)).ShouldBeEmpty();
        stored.More = 2;
        (await publish.ProjectAsync([entry], _view, Ct)).ShouldHaveSingleItem().Args["projected"].ShouldBe(3m);
    }

    [Fact]
    public async Task LIC_U_315_The_limit_of_the_trial_holds_after_its_end()
    {
        using var site = new ImportHarness(trial: true);
        await site.Validator.ValidateAsync(Ct);
        var registry = new FakeRegistryReader();
        var stored = new FakeDeviceCounts(registry, new TypeRef(TypeId.FromTrusted("core.door"), new SemVersion(1, 0, 0)));
        var usage = new UsageCalculator(registry, _classes, new FakeSessionRegistry(), new FakeMobileUserSightings(), new FakeRemoteHostsSource(),
            new FakeFeatureUsageSource(), site.Time);
        var publish = new PublishGuard(new LicenceGuard(site.Validator), usage, _classes, () => null, new SecondCount(stored, _classes));
        DraftEntry Switch(bool on)
        {
            var reference = new ConfigObjectRef("registry.device", Guid.CreateVersion7());
            JsonElement Door(bool enabled) => Json($$"""{"type":"core.door@1.0.0","enabled":{{(enabled ? "true" : "false")}}}""");
            _view.Live[reference] = new ConfigDocument(reference, 1, Door(!on));
            return new DraftEntry(Guid.CreateVersion7(), reference, EntryOperation.Update, 1, Door(on), site.Time.GetUtcNow());
        }

        site.Time.Advance(TimeSpan.FromDays(31));
        (await site.Validator.ValidateAsync(Ct)).State.ShouldBe(LicenceState.Unlicensed);

        stored.More = 49;
        (await publish.ProjectAsync([Switch(on: true)], _view, Ct)).ShouldBeEmpty("switched off for a repair");
        stored.More = 50;
        (await publish.ProjectAsync([Switch(on: true)], _view, Ct)).ShouldHaveSingleItem().Args["allowed"].ShouldBe(50m);
        (await publish.ProjectAsync([Switch(on: false), Switch(on: true)], _view, Ct)).ShouldBeEmpty("one in the place of another");
    }

    private static PackageInfo Package(string licenceClass, string? key) => new(PackageId.FromTrusted("vendor.p"), new SemVersion(1, 0, 0), PackageState.Active,
        "v", "c", "s", null, [], new LicenceRequirement(licenceClass, key), [], "inProcessAllowed", [], false, DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task LIC_U_073_A_new_connection_needs_the_feature_and_a_site_that_is_not_restricted()
    {
        var gate = new ConnectionGuard(_guard, () => []);
        await RestrictAsync();
        gate.Admit(Package("included", null), "s").Error.Code.Value.ShouldBe(LicensingErrors.Restricted);

        (await _node.Importer.ImportAsync(LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(featuresJson: """["int.salto"]""")), UserId.New(), Ct))
            .IsSuccess.ShouldBeTrue();

        gate.Admit(Package("included", null), "s").IsSuccess.ShouldBeTrue();
        gate.Admit(Package("standard", "salto"), "s").IsSuccess.ShouldBeTrue();
        gate.Admit(Package("advanced", "milestone"), "s").Error.Code.Value.ShouldBe(LicensingErrors.FeatureMissing);
    }

    [Fact]
    public async Task LIC_U_126_The_trial_has_no_seat_limit()
    {
        using var trial = new ImportHarness(trial: true);
        await trial.Validator.ValidateAsync(Ct);
        var sessions = new FakeSessionRegistry();
        var seats = new SeatGuard(new LicenceGuard(trial.Validator), () => sessions, () => throw new NotSupportedException());

        for (var client = 1; client <= 40; client++)
        {
            foreach (var kind in new[] { ClientKind.Desktop, ClientKind.Web })
            {
                var instance = kind + client.ToString(System.Globalization.CultureInfo.InvariantCulture);
                (await seats.AdmitAsync(Someone(), new ClientContext(kind, instance), AdmissionPhase.SignIn, Ct)).IsSuccess.ShouldBeTrue();
                sessions.Active.Add(FakeSessionRegistry.Make(kind, instance));
            }
        }
    }

    [Fact]
    public async Task LIC_U_123_The_trial_includes_any_two_integrations()
    {
        using var trial = new ImportHarness(trial: true);
        await trial.Validator.ValidateAsync(Ct);
        List<string> used = ["int.salto"];
        var gate = new ConnectionGuard(new LicenceGuard(trial.Validator), () => used);

        gate.Admit(Package("standard", "milestone"), "s").IsSuccess.ShouldBeTrue();
        used.Add("int.milestone");

        gate.Admit(Package("standard", "salto"), "s").IsSuccess.ShouldBeTrue();
        gate.Admit(Package("standard", "spc"), "s").Error.Code.Value.ShouldBe(LicensingErrors.FeatureMissing);
    }

    private static User Someone(bool administrator = false, UserKind kind = UserKind.Person) => new(UserId.New(), "a", "A", null, null, "en", null, kind,
        true, administrator, AuthSource.Local, null, null, null, null, new HashSet<ClientKind>(), [], null!, default!, null, false, null, null, 0);

    [Fact]
    public async Task LIC_U_072_Seats_refuse_a_new_sign_in_only_with_one_more_for_an_administrator()
    {
        (await _node.Importer.ImportAsync(LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(quotasJson: """{"desktopSeats":1}""")), UserId.New(), Ct))
            .IsSuccess.ShouldBeTrue();
        var sessions = new FakeSessionRegistry();
        var seats = new SeatGuard(_guard, () => sessions, () => throw new NotSupportedException());
        var taken = _node.Time.GetUtcNow();
        sessions.Active.Add(FakeSessionRegistry.Make(ClientKind.Desktop, "one") with { CreatedAt = taken });
        async Task<Result> SignInAsync(User user, string instance, AdmissionPhase phase = AdmissionPhase.SignIn) =>
            await seats.AdmitAsync(user, new ClientContext(ClientKind.Desktop, instance), phase, Ct);

        var refused = await SignInAsync(Someone(), "two");

        refused.Error.Code.Value.ShouldBe(LicensingErrors.SeatsExhausted);
        refused.Error.Args["kind"].ShouldBe("desktop");
        refused.Error.Args["since"].ShouldBe(taken);
        (await SignInAsync(Someone(), "one")).IsSuccess.ShouldBeTrue();
        (await SignInAsync(Someone(), "two", AdmissionPhase.Refresh)).IsSuccess.ShouldBeTrue();
        (await SignInAsync(Someone(administrator: true), "two")).IsSuccess.ShouldBeTrue();
        sessions.Active.Add(FakeSessionRegistry.Make(ClientKind.Desktop, "two") with { CreatedAt = taken });
        (await SignInAsync(Someone(administrator: true), "three")).IsSuccess.ShouldBeFalse();
        (await SignInAsync(Someone(kind: UserKind.BreakGlass), "three")).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task LIC_U_074_History_older_than_seven_days_is_not_shown_while_restricted()
    {
        var window = new HistoryWindowGuard(_guard, _node.Time);
        window.OldestShown.ShouldBeNull();

        await RestrictAsync();

        var oldest = _node.Time.GetUtcNow() - HistoryWindowGuard.Shown;
        window.OldestShown.ShouldBe(oldest);
        window.Refuse(oldest).ShouldBeNull();
        var refused = window.Refuse(oldest.AddSeconds(-1))!;
        refused.Code.Value.ShouldBe(HistoryWindows.Refused);
        refused.Args["from"].ShouldBe(oldest);
    }

    [Fact]
    public async Task LIC_U_075_Report_schedules_are_paused_while_the_site_is_restricted()
    {
        var gate = new Watchpoint.Licensing.Internal.Validation.LicenceGate(_node.Validator, _node.Time);
        gate.ReportSchedulesPaused.ShouldBeFalse();

        await RestrictAsync();

        gate.ReportSchedulesPaused.ShouldBeTrue();
    }

    [Fact]
    public void LIC_U_124_The_licence_hooks_into_nothing_but_publishing_new_connections_and_sign_in()
    {
        // Ingest, states, alarms, notifications, commands, video, security, backup and updates are never asked: a new hook
        // of the licence has to be added here on purpose.
        // INodeStanding (CLU §4.6, architect 2026-12-26): which node of a cluster works first, never whether one works: CLU-U-111.
        // IRemoteHostAdmission (#1031, architect 2027-01-02): one more remote host above the limit; never one that is paired.
        var services = new ServiceCollection().AddWatchpointLicensing();

        services.Where(s => s.ServiceType.IsInterface && s.ServiceType.Assembly != typeof(LicensingModule).Assembly && s.ServiceType.Assembly.GetName().Name!.StartsWith("Watchpoint", StringComparison.Ordinal))
            .Select(s => s.ServiceType.Name).Where(n => n != "IModuleStorageRegistration").Distinct().Order(StringComparer.Ordinal)
            .ShouldBe(["IConnectionAdmission", "IHistoryWindow", "ILicenceProjection", "INodeStanding", "IRemoteHostAdmission", "ISessionAdmission"]);
    }

    [Fact]
    public void LIC_U_125_A_publish_cannot_create_a_connection_so_the_admission_is_the_only_way_in()
    {
        var entry = new DraftEntry(Guid.CreateVersion7(), new ConfigObjectRef("integrations.connection", Guid.CreateVersion7()), EntryOperation.Create, null,
            Json("""{"name":{"default":"a"},"package":"vendor.p"}"""), _node.Time.GetUtcNow());

        var change = IntegrationsDocuments.ToChange(DispatchProxy.Create<IConnectionManager, Unused>(), entry);

        change.Error.Code.Value.ShouldBe(ConfigurationErrors.PublishNotSupported);
    }

#pragma warning disable CA1852 // A proxy type cannot be sealed.
    private class Unused : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw new NotSupportedException();
    }
#pragma warning restore CA1852

    private sealed class View : IDraftView
    {
        public Dictionary<ConfigObjectRef, ConfigDocument> Live { get; } = [];

        public ValueTask<ConfigDocument?> GetLiveAsync(ConfigObjectRef reference, CancellationToken ct) => ValueTask.FromResult(Live.GetValueOrDefault(reference));

        public ValueTask<DraftObjectState> GetAsync(ConfigObjectRef reference, CancellationToken ct) => throw new NotSupportedException();
    }
}
