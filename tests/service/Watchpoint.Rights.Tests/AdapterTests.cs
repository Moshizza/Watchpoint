using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Adapters;
using Watchpoint.Rights.Internal.Configuration;
using Watchpoint.Rights.Internal.Groups;
using Watchpoint.Testing.Scheduling;
using Xunit;
using ApiVisibleScope = Watchpoint.Api.Contracts.IVisibleScope;

namespace Watchpoint.Rights.Tests;

/// <summary>Adapters (ICurrentUser, CMD, ALM), user groups and the CFG object type (RGT §6.1, §7, §5).</summary>
public sealed class AdapterTests
{
    private const string View = "operate.devices.view";

    private static (CommandDefinition Command, TypeId Type) LockCommand(Harness h)
    {
        var type = h.Types.Add("ac.lock", Category.AccessControl, null, "openable.open");
        return (h.Types.Get(new TypeRef(type, new SemVersion(1, 0, 0))).Value.Commands.Values.Single(), type);
    }

    [Fact]
    public async Task RGT_U_026_Current_user_adapter_filters_permission_and_visible_scope()
    {
        using var h = new Harness();
        var adapter = new PermissionEvaluatorAdapter(h.Evaluator, h.Time);
        var u = h.NewUser();
        await h.Give(u, Harness.Grant(u, View, new GrantScope(LocationsSubtree: [h.BuildingA])));
        var user = new FakeCurrentUser(u, false);

        (await adapter.HasPermissionAsync(user, PermissionCode.FromTrusted(View), CancellationToken.None)).ShouldBeTrue();
        (await adapter.HasPermissionAsync(user, PermissionCode.FromTrusted("alarms.view"), CancellationToken.None)).ShouldBeFalse();
        var scope = await adapter.GetVisibleScopeAsync(user, PermissionCode.FromTrusted(View), CancellationToken.None);
        scope.IsEverything.ShouldBeFalse();
        scope.Devices!.ShouldBe([h.DoorA1, h.CameraA], ignoreOrder: true);

        var admin = new FakeCurrentUser(h.NewUser(admin: true), true);
        (await adapter.HasPermissionAsync(admin, PermissionCode.FromTrusted("config.rights.edit"), CancellationToken.None)).ShouldBeTrue();
        (await adapter.GetVisibleScopeAsync(admin, PermissionCode.FromTrusted(View), CancellationToken.None)).IsEverything.ShouldBeTrue();
        (await adapter.HasPermissionAsync(FakeCurrentUser.Anonymous, PermissionCode.FromTrusted(View), CancellationToken.None)).ShouldBeFalse();
    }

    [Fact]
    public async Task RGT_U_027_Command_authorizer_maps_constraints_and_denials()
    {
        using var h = new Harness();
        h.Calendars.Daily("office", 8, 18);
        var (command, _) = LockCommand(h);
        var authorizer = new CommandAuthorizer(h.Evaluator, h.Time);
        var u = h.NewUser();
        var code = "commands." + command.Path.Value;
        await h.Give(u, Harness.Grant(u, code, schedule: "office", constraints: new GrantConstraints(true, true, true, ClientKinds: new HashSet<ClientKind> { ClientKind.Desktop })),
            Harness.Grant(u, "commands.priority.critical"));
        var device = h.Registry.GetDevice(h.DoorA1).Value;
        var args = new Dictionary<string, Watchpoint.Kernel.Values.WpValue>();
        CommandIssuer Issuer(ClientKind k) => new CommandIssuer.User(u, SessionId.New(), k, null);

        var ok = authorizer.Authorize(Issuer(ClientKind.Desktop), device, command, Risk.Normal, args, h.Now);
        ok.Allowed.ShouldBeTrue();
        ok.Constraints.ReasonRequired.ShouldBeTrue();
        ok.Constraints.ApprovalRequired.ShouldBeTrue();
        ok.Constraints.StepUpRequired.ShouldBeTrue();
        ok.Constraints.AllowedClientKinds!.ShouldBe([ClientKind.Desktop]);
        ok.Constraints.MayRaiseToCritical.ShouldBeTrue();

        authorizer.Authorize(Issuer(ClientKind.Web), device, command, Risk.Normal, args, h.Now).Denial!.Code.Value.ShouldBe("commands.client_kind_not_allowed");
        authorizer.Authorize(Issuer(ClientKind.Desktop), device, command, Risk.Normal, args, h.Now.AddHours(8)).Denial!.Code.Value.ShouldBe("commands.outside_schedule");
        var nobody = h.NewUser();
        authorizer.Authorize(new CommandIssuer.User(nobody, SessionId.New(), ClientKind.Desktop, null), device, command, Risk.Normal, args, h.Now).Denial!.Code.Value.ShouldBe("common.forbidden");
    }

    [Fact]
    public async Task RGT_U_145_A_command_moves_a_camera_with_the_ptz_priority_of_the_person()
    {
        using var h = new Harness();
        h.Calendars.Daily("office", 8, 18);
        var authorizer = new CommandAuthorizer(h.Evaluator, h.Time);
        var (chief, guard, presets) = (h.NewUser(), h.NewUser(), h.NewUser());
        await h.Give(chief, Harness.Grant(chief, "video.ptz", schedule: "office", constraints: new GrantConstraints(PtzPriority: 9)));
        await h.Give(guard, Harness.Grant(guard, "video.ptz"));

        authorizer.PtzPriorityOf(chief, h.DoorA1, h.Now).ShouldBe(9);
        authorizer.PtzPriorityOf(chief, h.DoorA1, h.Now.AddHours(8)).ShouldBe(1, "their right is for the office hours");
        authorizer.PtzPriorityOf(guard, h.DoorA1, h.Now).ShouldBe(5);
        authorizer.PtzPriorityOf(presets, h.DoorA1, h.Now).ShouldBe(1, "commands only: they move it when nobody else does");
    }

    [Fact]
    public async Task RGT_U_132_A_disabled_or_deleted_account_has_no_right_to_a_command_nor_to_approve_one()
    {
        using var h = new Harness();
        var (command, _) = LockCommand(h);
        var authorizer = new CommandAuthorizer(h.Evaluator, h.Time);
        var device = h.Registry.GetDevice(h.DoorA1).Value;
        foreach (var admin in new[] { false, true })
        {
            var (disabled, deleted) = (h.NewUser(admin: admin), h.NewUser(admin: admin));
            foreach (var user in new[] { disabled, deleted })
            {
                await h.Give(user, Harness.Grant(user, "commands." + command.Path.Value), Harness.Grant(user, "commands.approve"));
                (Requests(user), Approves(user)).ShouldBe((true, true));
            }

            h.Users.Disable(disabled);
            h.Users.Delete(deleted);
            foreach (var user in new[] { disabled, deleted })
            {
                (Requests(user), Approves(user)).ShouldBe((false, false));
            }
        }

        bool Requests(UserId user) => authorizer.Authorize(new CommandIssuer.User(user, SessionId.New(), ClientKind.Desktop, null), device, command, Risk.Normal,
            new Dictionary<string, Watchpoint.Kernel.Values.WpValue>(), h.Now).Allowed;
        bool Approves(UserId user) => h.Authorize(user, "commands.approve", h.DoorA1).Allowed;
    }

    [Fact]
    public async Task RGT_U_028_Script_identity_is_evaluated_like_a_user()
    {
        using var h = new Harness();
        var (command, _) = LockCommand(h);
        var authorizer = new CommandAuthorizer(h.Evaluator, h.Time);
        var script = h.NewUser(UserKind.Script);
        var device = h.Registry.GetDevice(h.DoorB).Value;
        var issuer = new CommandIssuer.Script(ScriptId.New(), script);
        var args = new Dictionary<string, Watchpoint.Kernel.Values.WpValue>();
        authorizer.Authorize(issuer, device, command, Risk.Normal, args, h.Now).Allowed.ShouldBeFalse();
        await h.Give(script, Harness.Grant(script, "commands.openable.*", new GrantScope(LocationsSubtree: [h.BuildingB])),
            Harness.Grant(script, "operate.devices.view", new GrantScope(LocationsSubtree: [h.BuildingB])));
        authorizer.Authorize(issuer, device, command, Risk.Normal, args, h.Now).Allowed.ShouldBeTrue();
        authorizer.Authorize(issuer, h.Registry.GetDevice(h.DoorA1).Value, command, Risk.Normal, args, h.Now).Allowed.ShouldBeFalse();
        authorizer.VisibleDevices(issuer)!.ShouldBe([h.DoorB, h.CameraB], ignoreOrder: true);
    }

    [Fact]
    public async Task RGT_U_029_Alarm_visibility_carries_the_priority_range()
    {
        using var h = new Harness();
        var u = h.NewUser();
        await h.Give(u, Harness.Grant(u, "alarms.view", new GrantScope(LocationsSubtree: [h.BuildingA]), constraints: new GrantConstraints(Priorities: new PriorityRange(2, 4))));
        var decision = h.Authorize(u, "alarms.view", h.DoorA1);
        decision.Allowed.ShouldBeTrue();
        decision.EffectiveConstraints.Priorities.ShouldBe(new PriorityRange(2, 4));
        h.Scope(u, "alarms.view").Devices!.ShouldBe([h.DoorA1, h.CameraA], ignoreOrder: true);
        h.Allowed(u, "alarms.view", h.DoorB).ShouldBeFalse();
    }

    [Fact]
    public async Task RGT_U_030_User_group_crud_and_managers_edit_membership_only()
    {
        using var h = new Harness();
        var bulk = new RecordingBulk();
        var groups = new UserGroupService(h.Persistence, h.Evaluator, bulk, h.Time);
        var admin = h.NewUser(admin: true);
        var manager = h.NewUser();
        var stranger = h.NewUser();
        var member = h.NewUser();
        var name = new LocalizedName("Night shift", new Dictionary<string, string>());

        (await groups.CreateAsync(name, null, [], [], stranger, CancellationToken.None)).Error.Kind.ShouldBe(ErrorKind.Forbidden);
        var g = (await groups.CreateAsync(name, "d", [member], [manager], admin, CancellationToken.None)).Value;
        g.Version.ShouldBe(1);
        groups.Get(g.Id).Value.Managers.ShouldBe([manager]);

        var added = await groups.UpdateAsync(g.Id, new UserGroupUpdate(Members: [member, stranger]), 1, manager, CancellationToken.None);
        added.Value.Members.Count.ShouldBe(2);
        (await groups.UpdateAsync(g.Id, new UserGroupUpdate(Name: name with { Default = "x" }), 2, manager, CancellationToken.None)).Error.Kind.ShouldBe(ErrorKind.Forbidden);
        (await groups.UpdateAsync(g.Id, new UserGroupUpdate(Managers: [stranger]), 2, manager, CancellationToken.None)).Error.Kind.ShouldBe(ErrorKind.Forbidden);
        (await groups.UpdateAsync(g.Id, new UserGroupUpdate(Members: []), 2, stranger, CancellationToken.None)).Error.Kind.ShouldBe(ErrorKind.Forbidden);
        (await groups.UpdateAsync(g.Id, new UserGroupUpdate(Members: []), 1, manager, CancellationToken.None)).Error.Kind.ShouldBe(ErrorKind.PreconditionFailed);
        (await groups.UpdateAsync(g.Id, new UserGroupUpdate(Name: name with { Default = "Renamed" }), 2, admin, CancellationToken.None)).Value.Name.Default.ShouldBe("Renamed");

        (await h.Persistence.LoadGroupsAsync(CancellationToken.None)).Single().Version.ShouldBe(3);
        (await groups.DeleteAsync(g.Id, manager, CancellationToken.None)).IsSuccess.ShouldBeFalse();
        (await groups.DeleteAsync(g.Id, admin, CancellationToken.None)).IsSuccess.ShouldBeTrue();
        groups.Get(g.Id).Error.Code.Value.ShouldBe("rights.group.not_found");
    }

    [Fact]
    public async Task RGT_U_136_Who_joins_or_leaves_a_group_is_told()
    {
        using var h = new Harness();
        var sink = new RecordingSink();
        var admin = h.NewUser(admin: true);
        var (first, second, third) = (h.NewUser(), h.NewUser(), h.NewUser());
        var groups = new UserGroupService(h.Persistence, h.Evaluator, new RecordingBulk(), h.Time, sink);
        await groups.LoadAsync(CancellationToken.None);

        var group = (await groups.CreateAsync(LocalizedName.Of("Guards"), null, [first, second], [], admin, CancellationToken.None)).Value;
        Told().ShouldBe([first, second], ignoreOrder: true);
        group = (await groups.UpdateAsync(group.Id, new UserGroupUpdate(Members: [second, third]), group.Version, admin, CancellationToken.None)).Value;
        Told().ShouldBe([first, third], ignoreOrder: true);
        (await groups.UpdateAsync(group.Id, new UserGroupUpdate(Description: "At night"), group.Version, admin, CancellationToken.None)).IsSuccess.ShouldBeTrue();
        Told().ShouldBeEmpty();
        (await groups.DeleteAsync(group.Id, admin, CancellationToken.None)).IsSuccess.ShouldBeTrue();
        Told().ShouldBe([second, third], ignoreOrder: true);

        // A group of the store: the first read tells nobody, a later one tells who another node moved.
        await h.Persistence.SaveGroupAsync(group with { Id = UserGroupId.New(), Version = 1 }, CancellationToken.None);
        await new UserGroupService(h.Persistence, h.Evaluator, new RecordingBulk(), h.Time, sink).LoadAsync(CancellationToken.None);
        Told().ShouldBeEmpty();
        await groups.LoadAsync(CancellationToken.None);
        Told().ShouldBe([second, third], ignoreOrder: true);

        UserId[] Told()
        {
            UserId[] told = [.. sink.Calls.SelectMany(c => c)];
            sink.Calls.Clear();
            return told;
        }
    }

    [Fact]
    public async Task RGT_U_031_Group_bulk_actions_call_identity_for_every_member()
    {
        using var h = new Harness();
        var bulk = new RecordingBulk();
        var groups = new UserGroupService(h.Persistence, h.Evaluator, bulk, h.Time);
        var admin = h.NewUser(admin: true);
        var a = h.NewUser();
        var b = h.NewUser();
        var g = (await groups.CreateAsync(new LocalizedName("g", new Dictionary<string, string>()), null, [a, b], [], admin, CancellationToken.None)).Value;
        bulk.FailFor = b;
        var until = h.Now.AddDays(30);

        foreach (var action in Enum.GetValues<GroupBulkAction>())
        {
            var failed = (await groups.BulkAsync(g.Id, action, until, admin, CancellationToken.None)).Value;
            failed.ShouldBe([b]);
        }

        bulk.Calls.Count.ShouldBe(10);
        bulk.Calls.Select(c => c.Action).Distinct().Count().ShouldBe(5);
        bulk.Calls.ShouldAllBe(c => c.Parameter == until);
        (await groups.BulkAsync(g.Id, GroupBulkAction.Disable, null, a, CancellationToken.None)).Error.Kind.ShouldBe(ErrorKind.Forbidden);
    }

    [Fact]
    public async Task RGT_U_032_Groups_hold_no_rights_grants_document_rejects_group_targets()
    {
        using var h = new Harness();
        var groupId = Guid.NewGuid();
        var type = new GrantsObjectType(h.Store, h.Catalogue, (_, _) => true, id => id == groupId);
        var content = GrantsObjectType.ToContent([Harness.Grant(h.NewUser(), View)]);
        var problems = await type.ValidateAsync(Entry(groupId, content), new EmptyDraft(), CancellationToken.None);
        problems.Single().Code.ShouldBe("rights.grant.group_target");
        (await type.ValidateAsync(Entry(Guid.NewGuid(), content), new EmptyDraft(), CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task RGT_U_033_Grants_object_type_validates_loads_and_applies()
    {
        using var h = new Harness();
        var type = new GrantsObjectType(h.Store, h.Catalogue, (key, _) => key == "office", _ => false);
        type.Type.ShouldBe("rights.grants");
        type.PermissionFor(ConfigAccess.Edit).Value.ShouldBe("config.rights.edit");
        type.PermissionFor(ConfigAccess.View).Value.ShouldBe("config.rights.view");
        type.PermissionFor(ConfigAccess.Publish).Value.ShouldBe("config.publish");

        var u = h.NewUser();
        var bad = GrantsObjectType.ToContent([Harness.Grant(u, "nope.thing"), Harness.Grant(u, View, schedule: "missing"), Harness.Grant(u, "alarms.mute", new GrantScope(Devices: [h.DoorA1]))]);
        var problems = await type.ValidateAsync(Entry(u.Value, bad), new EmptyDraft(), CancellationToken.None);
        problems.Select(p => p.Code).ShouldBe(["rights.permission.unknown", "rights.grant.invalid_scope", "rights.grant.calendar_unknown"], ignoreOrder: true);
        problems.ShouldAllBe(p => p.Severity == ProblemSeverity.Error);

        var good = GrantsObjectType.ToContent([Harness.Grant(u, "alarms.view", new GrantScope(LocationsSubtree: [h.BuildingA], Devices: [h.DoorB]), "office",
            new GrantConstraints(Priorities: new PriorityRange(1, 2)))]);
        (await type.ValidateAsync(Entry(u.Value, good), new EmptyDraft(), CancellationToken.None)).ShouldBeEmpty();
        (await type.LoadAsync(u.Value, CancellationToken.None)).ShouldBeNull();

        await type.ApplyAsync(u, good, CancellationToken.None);
        var loaded = (await type.LoadAsync(u.Value, CancellationToken.None))!;
        GrantsObjectType.TryParse(loaded.Content, u, out var parsed, out _).ShouldBeTrue();
        parsed.Single().Scope.LocationsSubtree.ShouldBe([h.BuildingA]);
        parsed.Single().Constraints.Priorities.ShouldBe(new PriorityRange(1, 2));
        h.Store.GetGrants(u).Single().ScheduleCalendar.ShouldBe("office");
        (await type.ValidateAsync(Entry(u.Value, null), new EmptyDraft(), CancellationToken.None)).Single().Code.ShouldBe("rights.grant.invalid_document");
    }

    [Fact]
    public async Task RGT_U_034_Me_permissions_lists_the_codes_held_anywhere()
    {
        using var h = new Harness();
        var u = h.NewUser();
        await h.Give(u, Harness.Grant(u, View, new GrantScope(LocationsSubtree: [h.BuildingA])), Harness.Grant(u, "alarms.*"));
        var codes = MyPermissions.Of(h.Catalogue, h.Evaluator, u, false, h.Now);
        codes.ShouldContain(View);
        codes.ShouldContain("alarms.acknowledge");
        codes.ShouldContain("alarms.view");
        codes.ShouldNotContain("config.rights.edit");
        MyPermissions.Of(h.Catalogue, h.Evaluator, u, true, h.Now).Count.ShouldBe(h.Catalogue.All.Count);
    }

    private static DraftEntry Entry(Guid id, System.Text.Json.JsonElement? content) =>
        new(Guid.NewGuid(), new ConfigObjectRef("rights.grants", id), EntryOperation.Update, null, content, DateTimeOffset.UnixEpoch);

    private sealed class RecordingBulk : IUserBulkActions
    {
        public List<(UserId User, GroupBulkAction Action, DateTimeOffset? Parameter)> Calls { get; } = [];

        public UserId? FailFor { get; set; }

        public Task<Result> RunAsync(UserId user, GroupBulkAction action, DateTimeOffset? parameter, UserId actor, CancellationToken ct)
        {
            Calls.Add((user, action, parameter));
            return Task.FromResult(user == FailFor ? Result.Failure(Error.Create(ErrorKind.Unprocessable, "x.failed")) : Result.Success());
        }
    }

    private sealed class FakeCurrentUser(UserId id, bool admin, bool authenticated = true) : ICurrentUser
    {
        public static FakeCurrentUser Anonymous { get; } = new(default, false, false);

        public bool IsAuthenticated => authenticated;

        public UserId UserId => id;

        public SessionId SessionId => default;

        public ClientKind ClientKind => ClientKind.Desktop;

        public bool IsAdministrator => admin;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => throw new NotSupportedException();

        public ValueTask<ApiVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) => throw new NotSupportedException();
    }
}
