using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Contracts.RightsCopy;
using Watchpoint.Rights.Internal.Configuration;
using Watchpoint.Rights.Internal.Escalation;
using Xunit;

namespace Watchpoint.Rights.Tests;

/// <summary>Drift indicator (RGT §9; RGT-U-074…079), escalation protection (RGT §10; RGT-U-080…086) and permission labels (RGT-U-090).</summary>
public sealed class DriftAndEscalationTests : IDisposable
{
    private readonly CopyHarness _h = new();

    private Harness H => _h.H;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task RGT_U_074_Drift_in_sync_after_a_copy_from_a_template()
    {
        var t = _h.Template("template", "operate.devices.view", "alarms.view");
        var u = _h.NewUser("u");
        var op = await _h.CopyAsync(CopyHarness.Request(t, [u]));

        _h.Drift.Get(u).ShouldBe(new DriftInfo(DriftStatus.InSync, t, op.Id, 0, 0, 0));
    }

    [Fact]
    public async Task RGT_U_074_Drift_in_sync_with_skipped_grants_and_translated_scopes()
    {
        var t = _h.TemplateWith("template", ("operate.devices.view", new GrantScope(LocationsSubtree: [H.BuildingA])), ("config.publish", null));
        var u = _h.NewUser("u");
        await _h.CopyAsync(CopyHarness.Request(t, [u], mappings: [new(ScopeEntityKind.Location, H.BuildingA.Value, H.BuildingB.Value)]));

        _h.Drift.Get(u).Status.ShouldBe(DriftStatus.InSync);
    }

    [Fact]
    public async Task RGT_U_075_Drift_template_changed()
    {
        var t = _h.Template("template", "operate.devices.view");
        var u = _h.NewUser("u");
        await _h.CopyAsync(CopyHarness.Request(t, [u]));

        await H.Give(t, [.. _h.GrantsOf(t), Harness.Grant(t, "operate.history.view")]);

        var drift = _h.Drift.Get(u);
        drift.Status.ShouldBe(DriftStatus.TemplateChanged);
        drift.MissingFromTemplate.ShouldBe(1);
    }

    [Fact]
    public async Task RGT_U_076_Drift_modified_manually_by_removal_change_or_addition()
    {
        var t = _h.Template("template", "operate.devices.view", "operate.history.view");
        var removed = _h.NewUser("removed");
        var changed = _h.NewUser("changed");
        var added = _h.NewUser("added");
        await _h.CopyAsync(CopyHarness.Request(t, [removed, changed, added]));
        H.Time.Advance(TimeSpan.FromMinutes(5));

        await H.Give(removed, [.. _h.GrantsOf(removed).Where(g => g.Permission.Value == "operate.devices.view")]);
        await H.Give(changed, [.. _h.GrantsOf(changed).Select(g => g.Permission.Value == "operate.history.view"
            ? g with { Scope = new GrantScope(LocationsSubtree: [H.BuildingA]) } : g)]);
        await H.Give(added, [.. _h.GrantsOf(added), Harness.Grant(added, "alarms.view") with { CreatedAt = H.Now }]);

        (_h.Drift.Get(removed).Status, _h.Drift.Get(removed).ChangedFromTemplate, _h.Drift.Get(removed).ManualAdditions).ShouldBe((DriftStatus.ModifiedManually, 1, 0));
        (_h.Drift.Get(changed).Status, _h.Drift.Get(changed).ChangedFromTemplate).ShouldBe((DriftStatus.ModifiedManually, 1));
        (_h.Drift.Get(added).Status, _h.Drift.Get(added).ManualAdditions, _h.Drift.Get(added).ChangedFromTemplate).ShouldBe((DriftStatus.ModifiedManually, 1, 0));
    }

    [Fact]
    public async Task RGT_U_077_Drift_template_changed_and_modified()
    {
        var t = _h.Template("template", "operate.devices.view", "operate.history.view");
        var u = _h.NewUser("u");
        await _h.CopyAsync(CopyHarness.Request(t, [u]));

        await H.Give(u, [.. _h.GrantsOf(u).Take(1)]);
        await H.Give(t, [.. _h.GrantsOf(t), Harness.Grant(t, "alarms.view")]);

        _h.Drift.Get(u).Status.ShouldBe(DriftStatus.TemplateChangedAndModified);
    }

    [Fact]
    public async Task RGT_U_078_Drift_not_from_template()
    {
        var person = _h.NewUser("person");
        await H.Give(person, Harness.Grant(person, "operate.devices.view"));
        var copied = _h.NewUser("copied");
        var manual = _h.NewUser("manual");
        await H.Give(manual, Harness.Grant(manual, "alarms.view"));
        await _h.CopyAsync(CopyHarness.Request(person, [copied]));

        _h.Drift.Get(copied).ShouldBe(DriftInfo.None);
        _h.Drift.Get(manual).ShouldBe(DriftInfo.None);
        _h.Drift.Get(UserId.New()).Status.ShouldBe(DriftStatus.NotFromTemplate);
    }

    [Fact]
    public async Task RGT_U_079_Drift_is_recomputed_when_the_template_changes()
    {
        var t = _h.Template("template", "operate.devices.view");
        var u = _h.NewUser("u");
        var v = _h.NewUser("v");
        await _h.CopyAsync(CopyHarness.Request(t, [u, v]));
        _h.Drift.GetMany([u, v]).Values.ShouldAllBe(d => d.Status == DriftStatus.InSync);

        await H.Give(t, Harness.Grant(t, "alarms.view"));

        _h.Drift.GetMany([u, v]).Values.ShouldAllBe(d => d.Status == DriftStatus.TemplateChanged);
        await H.Give(t, Harness.Grant(t, "operate.devices.view"));
        _h.Drift.Get(u).Status.ShouldBe(DriftStatus.InSync);
    }

    [Fact]
    public void RGT_U_080_Administrators_may_grant_anything()
    {
        var target = _h.NewUser("target");
        _h.Guard.CanGrant(_h.Admin, Harness.Grant(target, "config.publish")).IsSuccess.ShouldBeTrue();
        _h.Guard.CanGrant(_h.Admin, Harness.Grant(target, "*")).IsSuccess.ShouldBeTrue();
        _h.Guard.CanEdit(_h.Admin, target).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void RGT_U_081_Permission_not_held_is_denied()
    {
        var target = _h.NewUser("target");

        var denied = _h.Guard.CanGrant(_h.Actor, Harness.Grant(target, "config.publish"));

        denied.Error.Code.Value.ShouldBe(RightsErrors.EscalationDeniedCode);
        (denied.Error.Args["permission"], denied.Error.Args["reason"]).ShouldBe(((object?)"config.publish", (object?)"permission_not_held"));
        _h.Guard.CanGrant(_h.Actor, Harness.Grant(target, "operate.devices.view")).IsSuccess.ShouldBeTrue();
        _h.Guard.CanGrant(_h.Actor, Harness.Grant(target, "operate.*")).IsSuccess.ShouldBeTrue();
        _h.Guard.Reason(_h.Actor, Harness.Grant(target, "*")).ShouldBe("permission_not_held");
    }

    [Fact]
    public async Task RGT_U_082_Wider_scope_is_denied()
    {
        var actor = _h.NewUser("scoped");
        await H.Give(actor, Harness.Grant(actor, "config.rights.edit"), Harness.Grant(actor, "operate.devices.view", new GrantScope(LocationsSubtree: [H.BuildingA])));
        var target = _h.NewUser("target");
        string? Reason(GrantScope scope) => _h.Guard.Reason(actor, Harness.Grant(target, "operate.devices.view", scope));

        Reason(new GrantScope(LocationsSubtree: [H.Floor1])).ShouldBeNull();
        Reason(new GrantScope(Devices: [H.DoorA1])).ShouldBeNull();
        Reason(GrantScope.All).ShouldBe("scope_wider");
        Reason(new GrantScope(LocationsSubtree: [H.BuildingB])).ShouldBe("scope_wider");
        Reason(new GrantScope(Devices: [H.DoorB])).ShouldBe("scope_wider");
    }

    [Fact]
    public async Task RGT_U_083_Weaker_constraints_are_denied()
    {
        var actor = _h.NewUser("constrained");
        await H.Give(actor, Harness.Grant(actor, "config.rights.edit"),
            Harness.Grant(actor, "alarms.acknowledge", constraints: new GrantConstraints(RequireFourEyes: true)),
            Harness.Grant(actor, "alarms.view", constraints: new GrantConstraints(Priorities: new PriorityRange(1, 5))));
        var target = _h.NewUser("target");

        _h.Guard.Reason(actor, Harness.Grant(target, "alarms.acknowledge")).ShouldBe("constraints_weaker");
        _h.Guard.Reason(actor, Harness.Grant(target, "alarms.acknowledge", constraints: new GrantConstraints(RequireFourEyes: true, RequireReason: true))).ShouldBeNull();
        _h.Guard.Reason(actor, Harness.Grant(target, "alarms.view", constraints: new GrantConstraints(Priorities: new PriorityRange(0, 9)))).ShouldBe("constraints_weaker");
        _h.Guard.Reason(actor, Harness.Grant(target, "alarms.view", constraints: new GrantConstraints(Priorities: new PriorityRange(2, 4)))).ShouldBeNull();
    }

    [Fact]
    public async Task RGT_U_141_Nobody_gives_a_higher_ptz_priority_than_they_have()
    {
        static GrantConstraints Ptz(int priority) => new(PtzPriority: priority);
        var actor = _h.NewUser("operator");
        await H.Give(actor, Harness.Grant(actor, "config.rights.edit"),
            Harness.Grant(actor, "video.ptz"),
            Harness.Grant(actor, "video.ptz", new GrantScope(LocationsSubtree: [H.Floor1]), constraints: Ptz(8)));
        var target = _h.NewUser("target");
        string? Reason(GrantConstraints? constraints, GrantScope? scope = null) =>
            _h.Guard.Reason(actor, Harness.Grant(target, "video.ptz", scope ?? GrantScope.All, constraints: constraints ?? GrantConstraints.None));

        Reason(null).ShouldBeNull("5 is what everybody has who may move a camera");
        Reason(Ptz(5)).ShouldBeNull();
        Reason(Ptz(1)).ShouldBeNull();
        Reason(Ptz(6)).ShouldBe("constraints_weaker", "elsewhere they have 5");
        Reason(Ptz(8), new GrantScope(LocationsSubtree: [H.Floor1])).ShouldBeNull();
        Reason(Ptz(9), new GrantScope(LocationsSubtree: [H.Floor1])).ShouldBe("constraints_weaker");

        var low = _h.NewUser("low");
        await H.Give(low, Harness.Grant(low, "config.rights.edit"), Harness.Grant(low, "video.ptz", constraints: Ptz(3)));
        _h.Guard.Reason(low, Harness.Grant(target, "video.ptz")).ShouldBe("constraints_weaker", "without a number it is 5");
        _h.Guard.Reason(low, Harness.Grant(target, "video.ptz", constraints: Ptz(3))).ShouldBeNull();
    }

    [Fact]
    public async Task RGT_U_143_A_limit_counts_for_the_places_it_is_held_for()
    {
        var floor = new GrantScope(LocationsSubtree: [H.Floor1]);
        var none = GrantConstraints.None;
        var web = new HashSet<ClientKind> { ClientKind.Web };
        var desktop = new HashSet<ClientKind> { ClientKind.Desktop };

        // What the actor holds everywhere, what they hold on one floor, and a grant that only the second allows.
        (string Permission, GrantConstraints Everywhere, GrantConstraints OnTheFloor, GrantConstraints Given)[] cases =
        [
            ("alarms.acknowledge", new(RequireFourEyes: true), none, none),
            ("alarms.view", new(Priorities: new PriorityRange(1, 3)), new(Priorities: new PriorityRange(1, 9)), new(Priorities: new PriorityRange(2, 8))),
            ("alarms.view", new(ClientKinds: web), new(ClientKinds: desktop), new(ClientKinds: desktop)),
            ("alarms.shelve", new(MaxDuration: TimeSpan.FromHours(1)), new(MaxDuration: TimeSpan.FromHours(8)), new(MaxDuration: TimeSpan.FromHours(2))),
        ];
        foreach (var (permission, everywhere, onTheFloor, given) in cases)
        {
            var actor = _h.NewUser("actor-" + Guid.NewGuid().ToString("N")[..8]);
            await H.Give(actor, Harness.Grant(actor, "config.rights.edit"), Harness.Grant(actor, permission, constraints: everywhere), Harness.Grant(actor, permission, floor, constraints: onTheFloor));
            var target = _h.NewUser("target-" + Guid.NewGuid().ToString("N")[..8]);

            _h.Guard.Reason(actor, Harness.Grant(target, permission, floor, constraints: given)).ShouldBeNull(permission);
            _h.Guard.Reason(actor, Harness.Grant(target, permission, constraints: given)).ShouldBe("constraints_weaker", permission);
            _h.Guard.Reason(actor, Harness.Grant(target, permission, constraints: everywhere)).ShouldBeNull(permission);
        }
    }

    [Fact]
    public async Task RGT_U_144_Limits_of_several_grants_for_a_place_work_together()
    {
        var actor = _h.NewUser("several");
        await H.Give(actor, Harness.Grant(actor, "config.rights.edit"),
            Harness.Grant(actor, "alarms.view", new GrantScope(LocationsSubtree: [H.BuildingA]), constraints: new(Priorities: new PriorityRange(1, 5), ClientKinds: new HashSet<ClientKind> { ClientKind.Web })),
            Harness.Grant(actor, "alarms.view", new GrantScope(LocationsSubtree: [H.BuildingA]), constraints: new(Priorities: new PriorityRange(4, 9), ClientKinds: new HashSet<ClientKind> { ClientKind.Desktop })));
        var target = _h.NewUser("target");
        var both = new GrantConstraints(Priorities: new PriorityRange(1, 9), ClientKinds: new HashSet<ClientKind> { ClientKind.Web, ClientKind.Desktop });

        // As the evaluator joins them for a device of the building (RGT §6 step 5).
        _h.Guard.Reason(actor, Harness.Grant(target, "alarms.view", new GrantScope(LocationsSubtree: [H.Floor1]), constraints: both)).ShouldBeNull();
        _h.Guard.Reason(actor, Harness.Grant(target, "alarms.view", new GrantScope(LocationsSubtree: [H.Floor1]), constraints: both with { ClientKinds = null })).ShouldBe("constraints_weaker");
        _h.Guard.Reason(actor, Harness.Grant(target, "alarms.view", new GrantScope(LocationsSubtree: [H.Floor1]), constraints: both with { Priorities = new PriorityRange(0, 9) })).ShouldBe("constraints_weaker");
    }

    [Fact]
    public async Task RGT_U_131_An_identity_is_chosen_only_by_who_holds_every_right_it_has()
    {
        var delegation = new RightsDelegation(H.Store, H.Users, _h.Guard);
        var actor = _h.NewUser("editor");
        await H.Give(actor, Harness.Grant(actor, "operate.devices.view", new GrantScope(LocationsSubtree: [H.BuildingA])), Harness.Grant(actor, "alarms.comment"));
        var robot = _h.NewUser("robot", UserKind.Script);
        delegation.Check(actor, robot).ShouldBeNull("it has no rights at all");

        await H.Give(robot, Harness.Grant(robot, "alarms.comment"), Harness.Grant(robot, "operate.devices.view", new GrantScope(LocationsSubtree: [H.Floor1])));
        delegation.Check(actor, robot).ShouldBeNull();

        await H.Give(robot, Harness.Grant(robot, "alarms.comment"), Harness.Grant(robot, "operate.devices.view"));
        delegation.Check(actor, robot).ShouldBe(new DelegationRefusal(PermissionCode.FromTrusted("operate.devices.view"), "scope_wider"));

        await H.Give(robot, Harness.Grant(robot, "config.publish"));
        delegation.Check(actor, robot).ShouldBe(new DelegationRefusal(PermissionCode.FromTrusted("config.publish"), "permission_not_held"));
        delegation.Check(_h.Admin, robot).ShouldBeNull();

        delegation.Check(actor, _h.Admin).ShouldBe(new DelegationRefusal(null, "administrator"));
        delegation.Check(actor, UserId.New()).ShouldBe(new DelegationRefusal(null, "identity_unknown"));
    }

    [Fact]
    public async Task RGT_U_084_Schedule_must_be_the_same_or_always()
    {
        H.Calendars.Daily("day", 8, 18);
        H.Calendars.Daily("night", 18, 8);
        var scheduled = _h.NewUser("scheduled");
        await H.Give(scheduled, Harness.Grant(scheduled, "config.rights.edit"), Harness.Grant(scheduled, "alarms.view", schedule: "day"));
        var target = _h.NewUser("target");

        _h.Guard.Reason(scheduled, Harness.Grant(target, "alarms.view", schedule: "day")).ShouldBeNull();
        _h.Guard.Reason(scheduled, Harness.Grant(target, "alarms.view")).ShouldBe("schedule_not_held");
        _h.Guard.Reason(scheduled, Harness.Grant(target, "alarms.view", schedule: "night")).ShouldBe("schedule_not_held");
        _h.Guard.Reason(_h.Actor, Harness.Grant(target, "alarms.view", schedule: "night")).ShouldBeNull();
    }

    [Fact]
    public async Task RGT_U_085_Nobody_changes_their_own_rights()
    {
        _h.Guard.CanEdit(_h.Actor, _h.Actor).Error.Code.Value.ShouldBe(RightsErrors.SelfChangeForbiddenCode);
        _h.Guard.CanEdit(_h.Admin, _h.Admin).Error.Code.Value.ShouldBe(RightsErrors.SelfChangeForbiddenCode);
        _h.Guard.CanChange(_h.Actor, _h.Actor, _h.GrantsOf(_h.Actor), []).Error.Code.Value.ShouldBe(RightsErrors.SelfChangeForbiddenCode);

        var published = await _h.QuickEdit.ApplyAsync([new EntryRequest(new ConfigObjectRef(GrantsObjectType.TypeName, _h.Actor.Value), EntryOperation.Delete,
            GrantsObjectType.VersionOf(_h.GrantsOf(_h.Actor)), null)], _h.Actor, null, CopyHarness.Ct);
        published.Error.Code.Value.ShouldBe(RightsErrors.SelfChangeForbiddenCode);
        _h.GrantsOf(_h.Actor).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task RGT_U_086_Removing_grants_of_others_needs_only_rights_edit()
    {
        var target = _h.NewUser("target");
        var before = new[] { Harness.Grant(target, "config.publish"), Harness.Grant(target, "operate.devices.view") };
        await H.Give(target, before);

        _h.Guard.CanChange(_h.Actor, target, before, [before[1]]).IsSuccess.ShouldBeTrue();
        _h.Guard.CanChange(_h.Actor, target, before, [before[1], Harness.Grant(target, "config.approve")]).Error.Code.Value.ShouldBe(RightsErrors.EscalationDeniedCode);

        var nobody = _h.NewUser("nobody");
        var denied = _h.Guard.CanChange(nobody, target, before, [before[1]]);
        denied.Error.Args["reason"].ShouldBe("rights_edit_required");

        var removed = await _h.QuickEdit.ApplyAsync([new EntryRequest(new ConfigObjectRef(GrantsObjectType.TypeName, target.Value), EntryOperation.Update, GrantsObjectType.VersionOf(before),
            GrantsObjectType.ToContent([before[1]]))], _h.Actor, null, CopyHarness.Ct);
        removed.IsSuccess.ShouldBeTrue();
        _h.GrantsOf(target).ShouldBe([before[1]]);
    }

    [Fact]
    public void RGT_U_102_Every_configuration_object_type_names_permissions_of_the_catalogue()
    {
        foreach (var type in Watchpoint.Configuration.Adapters.ModuleObjectTypes.Create(new NoDocuments()))
        {
            foreach (var access in Enum.GetValues<ConfigAccess>())
            {
                H.Catalogue.Get(type.PermissionFor(access)).IsSuccess.ShouldBeTrue($"{type.Type} {access}: {type.PermissionFor(access).Value}");
            }
        }
    }

    private sealed class NoDocuments : IConfigDocumentSource
    {
        public Task<ConfigDocument?> LoadAsync(string type, Guid id, CancellationToken ct) => Task.FromResult<ConfigDocument?>(null);

        public IAsyncEnumerable<ConfigDocument> ListAsync(string type, CancellationToken ct) => AsyncEnumerable.Empty<ConfigDocument>();
    }

    [Fact]
    public void RGT_U_090_Every_permission_has_a_label_and_description_in_en_fr_ar()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CLAUDE.md")) && Directory.GetParent(root) is { } parent)
        {
            root = parent.FullName;
        }

        var missing = new List<string>();
        foreach (var language in new[] { "en", "fr", "ar" })
        {
            var bundle = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "src", "ui", "packages", "i18n", "locales", language, "app.json")))!;
            foreach (var definition in H.Catalogue.All)
            {
                foreach (var key in new[] { definition.LabelKey, definition.DescriptionKey })
                {
                    JsonNode? node = bundle;
                    foreach (var part in key.Split('.'))
                    {
                        node = node?[part];
                    }

                    if (node is not JsonValue value || string.IsNullOrWhiteSpace(value.GetValue<string>()))
                    {
                        missing.Add(language + ": " + key);
                    }
                }
            }
        }

        H.Catalogue.All.Count.ShouldBeGreaterThan(40);
        missing.ShouldBeEmpty();
    }
}
