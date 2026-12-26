using System.Diagnostics;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Contracts.RightsCopy;
using Watchpoint.Rights.Internal.Copy;
using Watchpoint.Rights.Internal.Storage;
using Xunit;

namespace Watchpoint.Rights.Tests;

/// <summary>The rights-copy tool (spec RGT §8; RGT-U-051…073, 087…089).</summary>
public sealed class RightsCopyTests : IDisposable
{
    private readonly CopyHarness _h = new();

    private Harness H => _h.H;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task RGT_U_051_Targets_come_from_users_and_groups_deduplicated_with_exclusions()
    {
        var t = _h.Template("template", "operate.devices.view");
        var u1 = _h.NewUser("u1");
        var u2 = _h.NewUser("u2");
        var u3 = _h.NewUser("u3");
        var admin = _h.NewUser("boss", admin: true);
        var disabled = _h.NewUser("gone", enabled: false);
        var group = await _h.GroupAsync(u2, u3, admin, disabled);

        var preview = await _h.PreviewAsync(CopyHarness.Request(t, [u1, u2], [group]));

        preview.Targets.Select(x => x.User).ShouldBe([u1, u2, u3, admin, disabled]);
        preview.Targets.Where(x => x.Status == TargetStatus.Included).Select(x => x.User).ShouldBe([u1, u2, u3]);
        preview.Targets.Single(x => x.User == admin).SkipReason.ShouldBe(RightsErrors.CopyTargetAdministratorCode);
        preview.Targets.Single(x => x.User == disabled).SkipReason.ShouldBe(RightsErrors.CopyTargetDisabledCode);

        // Without exclusions an administrator's copy includes both; a non-administrator's still leaves the administrator out (U8, IDN §3).
        var all = await _h.PreviewAsync(CopyHarness.Request(t, [admin, disabled], exclusions: new CopyExclusions(SkipAdministrators: false, SkipDisabled: false)), _h.Admin);
        all.Targets.ShouldAllBe(x => x.Status == TargetStatus.Included);
        var byActor = await _h.PreviewAsync(CopyHarness.Request(t, [admin, disabled], exclusions: new CopyExclusions(SkipAdministrators: false, SkipDisabled: false)));
        byActor.Targets.Single(x => x.User == admin).SkipReason.ShouldBe(RightsErrors.CopyTargetAdministratorCode);
        byActor.Targets.Single(x => x.User == disabled).Status.ShouldBe(TargetStatus.Included);
        (await _h.Copy.PreviewAsync(CopyHarness.Request(t, [], [UserGroupId.New()]), _h.Actor, CopyHarness.Ct)).Error.Code.Value.ShouldBe(RightsErrors.GroupNotFoundCode);
    }

    [Fact]
    public async Task RGT_U_052_Actor_and_source_are_skipped_with_reasons()
    {
        var t = _h.Template("template", "operate.devices.view");
        var unknown = UserId.New();

        var preview = await _h.PreviewAsync(CopyHarness.Request(t, [_h.Actor, t, unknown]));

        preview.Targets.Select(x => (x.User, x.Status, x.SkipReason)).ShouldBe([
            (_h.Actor, TargetStatus.Skipped, RightsErrors.SelfChangeForbiddenCode),
            (t, TargetStatus.Skipped, RightsErrors.CopyTargetIsSourceCode),
            (unknown, TargetStatus.Skipped, RightsErrors.CopyTargetUnknownCode)]);
        preview.TotalAdded.ShouldBe(0);
    }

    [Fact]
    public async Task RGT_U_053_Scope_ids_are_translated()
    {
        var t = _h.TemplateWith("template",
            ("operate.devices.view", new GrantScope(LocationsSubtree: [H.BuildingA])),
            ("operate.history.view", new GrantScope(Servers: [H.Server1])),
            ("operate.events.view", new GrantScope(Devices: [H.DoorA1])),
            ("alarms.view", new GrantScope(TagsAny: [H.TagFront], TagsExclude: [H.TagFront])));
        var u = _h.NewUser("u");
        ScopeMapping[] mappings =
        [
            new(ScopeEntityKind.Location, H.BuildingA.Value, H.BuildingB.Value), new(ScopeEntityKind.Server, H.Server1.Value, H.Server2.Value),
            new(ScopeEntityKind.Device, H.DoorA1.Value, H.DoorB.Value), new(ScopeEntityKind.Tag, H.TagFront.Value, H.TagRear.Value),
        ];

        await _h.CopyAsync(CopyHarness.Request(t, [u], mappings: mappings));

        var grants = _h.GrantsOf(u).ToDictionary(g => g.Permission.Value, g => g.Scope);
        grants["operate.devices.view"].LocationsSubtree.ShouldBe([H.BuildingB]);
        grants["operate.history.view"].Servers.ShouldBe([H.Server2]);
        grants["operate.events.view"].Devices.ShouldBe([H.DoorB]);
        grants["alarms.view"].TagsAny.ShouldBe([H.TagRear]);
        grants["alarms.view"].TagsExclude.ShouldBe([H.TagRear]);
    }

    [Fact]
    public async Task RGT_U_054_Untranslatable_references_are_kept_with_a_warning()
    {
        var building = H.Registry.AddLocation(H.Root, "C", LocationKind.Building);
        var t = _h.TemplateWith("template",
            ("operate.devices.view", new GrantScope(LocationsSubtree: [H.BuildingA], Servers: [H.Server1])),
            ("operate.history.view", new GrantScope(LocationsSubtree: [H.Floor1])));
        var u = _h.NewUser("u");

        var preview = await _h.PreviewAsync(CopyHarness.Request(t, [u], mappings: [new(ScopeEntityKind.Location, H.BuildingA.Value, building.Value),
            new(ScopeEntityKind.Location, H.Floor1.Value, Guid.NewGuid())]));

        var added = preview.Targets[0].Grants.Single().After!;
        added.Scope.LocationsSubtree.ShouldBe([building]);
        added.Scope.Servers.ShouldBe([H.Server1]);
        preview.Warnings.ShouldContain(w => w.Code == RightsErrors.CopyWarningUntranslatedCode && (string)w.Args["kind"]! == "Server"
            && (string)w.Args["id"]! == H.Server1.Value.ToString());
        preview.Warnings.ShouldContain(w => w.Code == RightsErrors.CopyWarningLocationKindCode && (string)w.Args["from"]! == "Zone" && (string)w.Args["to"]! == "Building");
        preview.Targets[0].SkippedGrants.Single().ReasonCode.ShouldBe(RightsErrors.CopyScopeNotTranslatableCode);
        preview.Warnings.ShouldAllBe(w => w.Severity == ProblemSeverity.Warning);
    }

    [Fact]
    public async Task RGT_U_055_Replace_gives_the_source_rights()
    {
        var t = _h.Template("template", "operate.devices.view");
        var u = _h.NewUser("u");
        await H.Give(u, Harness.Grant(u, "alarms.view"));

        var preview = await _h.PreviewAsync(CopyHarness.Request(t, [u]));
        preview.Targets[0].Grants.Select(g => (g.Kind, (g.After ?? g.Before)!.Permission.Value)).ShouldBe([
            (DiffKind.Removed, "alarms.view"), (DiffKind.Added, "operate.devices.view")]);
        await _h.Copy.ApplyAsync(preview.PreviewId, _h.Actor, null, CopyHarness.Ct);

        _h.GrantsOf(u).Select(g => g.Permission.Value).ShouldBe(["operate.devices.view"]);
    }

    [Fact]
    public async Task RGT_U_056_Replace_keeps_manual_grants_matching_KeepManualGrantsFor()
    {
        var t = _h.Template("template", "operate.devices.view");
        var u = _h.NewUser("u");
        await H.Give(u, Harness.Grant(u, "alarms.view"), Harness.Grant(u, "operate.events.view"));

        await _h.CopyAsync(CopyHarness.Request(t, [u], exclusions: new CopyExclusions(KeepManualGrantsFor: [PermissionCode.FromTrusted("alarms.*")])));

        _h.GrantsOf(u).Select(g => g.Permission.Value).Order().ShouldBe(["alarms.view", "operate.devices.view"]);
    }

    [Fact]
    public async Task RGT_U_057_Merge_adds_by_identity_and_keeps_identical_grants()
    {
        var t = _h.Template("template", "operate.devices.view", "operate.history.view");
        var u = _h.NewUser("u");
        var existing = Harness.Grant(u, "operate.devices.view");
        await H.Give(u, existing, Harness.Grant(u, "alarms.view"));

        var preview = await _h.PreviewAsync(CopyHarness.Request(t, [u], mode: CopyMode.Merge));
        preview.Targets[0].Grants.Select(g => (g.Kind, g.After!.Permission.Value)).ShouldBe([(DiffKind.Added, "operate.history.view")]);
        await _h.Copy.ApplyAsync(preview.PreviewId, _h.Actor, null, CopyHarness.Ct);

        _h.GrantsOf(u).Count.ShouldBe(3);
        _h.GrantsOf(u).Single(g => g.Permission.Value == "operate.devices.view").ShouldBe(existing);
    }

    [Fact]
    public async Task RGT_U_058_Remove_removes_identical_grants_only()
    {
        var t = _h.Template("template", "operate.devices.view");
        var u = _h.NewUser("u");
        await H.Give(u, Harness.Grant(u, "operate.devices.view"), Harness.Grant(u, "operate.devices.view", new GrantScope(LocationsSubtree: [H.BuildingA])),
            Harness.Grant(u, "alarms.view"));

        await _h.CopyAsync(CopyHarness.Request(t, [u], mode: CopyMode.Remove));

        _h.GrantsOf(u).Count.ShouldBe(2);
        _h.GrantsOf(u).ShouldNotContain(g => g.Permission.Value == "operate.devices.view" && g.Scope.Everything);
    }

    [Fact]
    public async Task RGT_U_059_Field_writes_are_retried_once_on_a_version_conflict_and_failures_are_returned()
    {
        var t = _h.Template("template", "operate.devices.view");
        _h.Directory.Set(_h.Directory.Find(t)! with { Language = "fr" });
        var u = _h.NewUser("u");
        var v = _h.NewUser("v");

        _h.Directory.Failures.Enqueue(CommonErrors.VersionConflict("1", "2"));
        var retried = await _h.CopyAsync(CopyHarness.Request(t, [u], what: CopyWhat.Grants | CopyWhat.Language));
        retried.FieldFailures.ShouldBeNull();
        _h.Directory.Find(u)!.Language.ShouldBe("fr");

        _h.Directory.Failures.Enqueue(CommonErrors.Forbidden(PermissionCode.FromTrusted("config.users.edit")));
        var failed = await _h.CopyAsync(CopyHarness.Request(t, [v], what: CopyWhat.Grants | CopyWhat.Language));
        failed.FieldFailures.ShouldBe([new FieldWriteFailure("user", v.Value, "common.forbidden")]);
        _h.Directory.Find(v)!.Language.ShouldBe("en");
        _h.GrantsOf(v).Single().Permission.Value.ShouldBe("operate.devices.view"); // the grants are published all the same
        CopyJson.Applied(CopyJson.Applied(_h.Copy.FindOperation(failed.Id)!)).FieldFailures.ShouldBe(failed.FieldFailures); // as stored in copy_operations.applied
    }

    [Fact]
    public async Task RGT_U_059_Other_fields_follow_the_What_flags_and_mode()
    {
        var t = _h.Template("template");
        _h.Directory.Set(_h.Directory.Find(t)! with
        {
            AllowedClients = new HashSet<ClientKind> { ClientKind.Web },
            Workstations = ["ws1"],
            Language = "fr",
            Mfa = MfaPolicy.Required,
            SessionPolicy = SessionPolicy.Default with { MaxConcurrentSessions = 2 },
        });
        var group = await _h.GroupAsync(t);
        var u = _h.NewUser("u");
        var v = _h.NewUser("v");
        var w = _h.NewUser("w");
        var other = await _h.GroupAsync(w);
        const CopyWhat fields = CopyWhat.ClientAccess | CopyWhat.Workstations | CopyWhat.SessionPolicy | CopyWhat.Language | CopyWhat.MfaPolicy | CopyWhat.GroupMemberships;

        await _h.CopyAsync(CopyHarness.Request(t, [u], what: fields, mode: CopyMode.Replace));
        await _h.CopyAsync(CopyHarness.Request(t, [v], what: fields, mode: CopyMode.Merge));
        _h.Directory.Set(_h.Directory.Find(w)! with { AllowedClients = new HashSet<ClientKind> { ClientKind.Desktop, ClientKind.Web } });
        var removed = await _h.PreviewAsync(CopyHarness.Request(t, [w], what: fields, mode: CopyMode.Remove));
        await _h.Copy.ApplyAsync(removed.PreviewId, _h.Actor, null, CopyHarness.Ct);

        var cu = _h.Directory.Find(u)!;
        cu.AllowedClients.ShouldBe([ClientKind.Web], ignoreOrder: true);
        cu.Workstations.ShouldBe(["ws1"]);
        (cu.Language, cu.Mfa, cu.SessionPolicy.MaxConcurrentSessions).ShouldBe(("fr", MfaPolicy.Required, 2));
        _h.Directory.Find(v)!.AllowedClients.ShouldBe([ClientKind.Desktop, ClientKind.Web], ignoreOrder: true);
        _h.Groups.Get(group).Value.Members.ShouldContain(u);
        _h.Groups.Get(group).Value.Members.ShouldContain(v);

        var cw = _h.Directory.Find(w)!;
        cw.AllowedClients.ShouldBe([ClientKind.Desktop]);
        cw.Language.ShouldBe("en");
        removed.Targets[0].Fields.Select(f => f.Field).ShouldBe(["clientAccess"]);
        _h.Groups.Get(other).Value.Members.ShouldBe([w]);
    }

    [Fact]
    public async Task RGT_U_060_Copied_grants_are_tagged_with_the_source_and_template_flag()
    {
        var t = _h.Template("template", "operate.devices.view");
        var person = _h.NewUser("person");
        await H.Give(person, Harness.Grant(person, "alarms.view"));
        var u = _h.NewUser("u");
        var v = _h.NewUser("v");

        var fromTemplate = await _h.CopyAsync(CopyHarness.Request(t, [u]));
        await _h.CopyAsync(CopyHarness.Request(person, [v]));

        _h.GrantsOf(u).Single().Source.ShouldBe(new GrantSource.CopiedFrom(t, fromTemplate.Id, H.Now, true));
        _h.GrantsOf(u).Single().CreatedBy.ShouldBe(_h.Actor);
        _h.GrantsOf(v).Single().Source.ShouldBeOfType<GrantSource.CopiedFrom>().SourceWasTemplate.ShouldBeFalse();
    }

    [Fact]
    public async Task RGT_U_061_Grants_the_actor_cannot_give_are_skipped_with_reasons()
    {
        var t = _h.Template("template", "operate.devices.view", "config.publish");
        var u = _h.NewUser("u");

        var preview = await _h.PreviewAsync(CopyHarness.Request(t, [u]));
        await _h.Copy.ApplyAsync(preview.PreviewId, _h.Actor, null, CopyHarness.Ct);

        preview.Targets[0].SkippedGrants.Select(s => (s.Grant.Permission.Value, s.ReasonCode)).ShouldBe([("config.publish", RightsErrors.CopyActorLacksPermissionCode)]);
        _h.GrantsOf(u).Select(g => g.Permission.Value).ShouldBe(["operate.devices.view"]);

        var all = await _h.PreviewAsync(CopyHarness.Request(t, [u]), _h.Admin);
        all.Targets[0].SkippedGrants.ShouldBeEmpty();
    }

    [Fact]
    public async Task RGT_U_062_Warnings_for_sensitive_and_configuration_rights_and_relaxed_constraints()
    {
        var t = _h.Template("template", "operate.personalData.view", "config.registry.view", "alarms.view");
        var u = _h.NewUser("u");
        var v = _h.NewUser("v");
        await H.Give(u, Harness.Grant(u, "alarms.view", constraints: new GrantConstraints(Priorities: new PriorityRange(1, 5))));

        var preview = await _h.PreviewAsync(CopyHarness.Request(t, [u, v]), _h.Admin);

        var codes = preview.Warnings.Select(w => w.Code).ToList();
        preview.Warnings.Single(w => w.Code == RightsErrors.CopyWarningSensitiveGainedCode).Args["count"].ShouldBe(2);
        preview.Warnings.Single(w => w.Code == RightsErrors.CopyWarningSensitiveGainedCode).Args["permission"].ShouldBe("operate.personalData.view");
        preview.Warnings.Single(w => w.Code == RightsErrors.CopyWarningConfigurationGainedCode).Args["count"].ShouldBe(2);
        var relaxed = preview.Warnings.Single(w => w.Code == RightsErrors.CopyWarningConstraintsRelaxedCode);
        (relaxed.Args["permission"], relaxed.Args["constraint"], relaxed.Args["count"]).ShouldBe(((object?)"alarms.view", (object?)"PriorityRange", (object?)1));
        codes.ShouldNotContain(RightsErrors.CopyWarningNoChangeCode);

        await _h.Copy.ApplyAsync(preview.PreviewId, _h.Admin, null, CopyHarness.Ct);
        var again = await _h.PreviewAsync(CopyHarness.Request(t, [u, v]), _h.Admin);
        again.Warnings.Single(w => w.Code == RightsErrors.CopyWarningNoChangeCode).Args["count"].ShouldBe(2);
    }

    [Fact]
    public async Task RGT_U_063_Preview_counts_and_per_target_diffs()
    {
        var t = _h.Template("template", "operate.devices.view", "operate.history.view");
        await H.Give(t, Harness.Grant(t, "operate.devices.view"), Harness.Grant(t, "operate.history.view"),
            Harness.Grant(t, "alarms.view", constraints: new GrantConstraints(Priorities: new PriorityRange(1, 3))));
        var u = _h.NewUser("u");
        var v = _h.NewUser("v");
        await H.Give(u, Harness.Grant(u, "alarms.view"), Harness.Grant(u, "operate.events.view"));

        var preview = await _h.PreviewAsync(CopyHarness.Request(t, [u, v]));

        (preview.TotalAdded, preview.TotalRemoved, preview.TotalChanged).ShouldBe((5, 1, 1));
        var pu = preview.Targets.Single(x => x.User == u);
        pu.Grants.Select(g => (g.Kind, (g.After ?? g.Before)!.Permission.Value)).ShouldBe([
            (DiffKind.Changed, "alarms.view"), (DiffKind.Added, "operate.devices.view"), (DiffKind.Removed, "operate.events.view"), (DiffKind.Added, "operate.history.view")]);
        pu.DisplayName.ShouldBe("u");
        preview.Targets.Single(x => x.User == v).Grants.Count.ShouldBe(3);
        _h.GrantsOf(u).Count.ShouldBe(2, "a preview changes nothing");
    }

    [Fact]
    public async Task RGT_U_064_Preview_expires_after_15_minutes()
    {
        var t = _h.Template("template", "operate.devices.view");
        var u = _h.NewUser("u");
        var fresh = await _h.PreviewAsync(CopyHarness.Request(t, [u]));
        var old = await _h.PreviewAsync(CopyHarness.Request(t, [u]));

        H.Time.Advance(TimeSpan.FromMinutes(14));
        (await _h.Copy.ApplyAsync(fresh.PreviewId, _h.Actor, null, CopyHarness.Ct)).IsSuccess.ShouldBeTrue();
        H.Time.Advance(TimeSpan.FromMinutes(1));

        (await _h.Copy.ApplyAsync(old.PreviewId, _h.Actor, null, CopyHarness.Ct)).Error.Code.Value.ShouldBe(RightsErrors.CopyPreviewExpiredCode);
        (await _h.Copy.ApplyAsync(Guid.NewGuid(), _h.Actor, null, CopyHarness.Ct)).Error.Code.Value.ShouldBe(RightsErrors.CopyPreviewExpiredCode);
    }

    [Fact]
    public async Task RGT_U_065_Stale_preview_is_refused()
    {
        var t = _h.Template("template", "operate.devices.view");
        var u = _h.NewUser("u");
        var v = _h.NewUser("v");
        var preview = await _h.PreviewAsync(CopyHarness.Request(t, [u, v]));
        await H.Give(v, Harness.Grant(v, "alarms.view"));

        var result = await _h.Copy.ApplyAsync(preview.PreviewId, _h.Actor, null, CopyHarness.Ct);

        result.Error.Code.Value.ShouldBe(RightsErrors.CopyStalePreviewCode);
        result.Error.Args["users"].ShouldBe(1);
        _h.GrantsOf(u).ShouldBeEmpty();
        _h.QuickEdit.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task RGT_U_066_Apply_publishes_one_configuration_version_with_all_entries()
    {
        var t = _h.Template("template", "operate.devices.view");
        var u = _h.NewUser("u");
        var v = _h.NewUser("v");
        var w = _h.NewUser("w");
        await H.Give(w, Harness.Grant(w, "operate.devices.view"));

        var op = await _h.CopyAsync(CopyHarness.Request(t, [u, v, w]) with { Reason = "new shift" });

        var call = _h.QuickEdit.Calls.ShouldHaveSingleItem();
        call.Entries.Select(e => (e.Ref.Type, e.Ref.Id, e.Operation)).ShouldBe([
            ("rights.grants", u.Value, EntryOperation.Create), ("rights.grants", v.Value, EntryOperation.Create)], ignoreOrder: true);
        call.Comment.ShouldBe("new shift");
        op.ConfigVersion.ShouldBe(1);
        _h.GrantsOf(u).Count.ShouldBe(1);
        _h.GrantsOf(v).Count.ShouldBe(1);
    }

    [Fact]
    public async Task RGT_U_067_Apply_with_approval_required_waits_for_approval()
    {
        var t = _h.Template("template", "operate.devices.view");
        var u = _h.NewUser("u");
        _h.QuickEdit.RequireApproval = true;

        var op = await _h.CopyAsync(CopyHarness.Request(t, [u]));

        op.AwaitingDraft.ShouldNotBeNull();
        op.ConfigVersion.ShouldBe(0);
        _h.GrantsOf(u).ShouldBeEmpty();
    }

    [Fact]
    public async Task RGT_U_068_Operation_is_stored_with_the_applied_diff()
    {
        var t = _h.Template("template", "operate.devices.view");
        var u = _h.NewUser("u");
        var op = await _h.CopyAsync(CopyHarness.Request(t, [u], mappings: [new(ScopeEntityKind.Location, H.BuildingA.Value, H.BuildingB.Value)]));

        var history = await _h.Copy.HistoryAsync(new CopyHistoryQuery(User: u), new PageRequest(10), CopyHarness.Ct);
        history.Items.ShouldHaveSingleItem().Id.ShouldBe(op.Id);
        op.Applied.Single().Grants.Single().Kind.ShouldBe(DiffKind.Added);

        var reloaded = new RightsCopyService(H.Store, _h.Directory, _h.Groups, H.Catalogue, H.Registry, _h.Guard, H.Persistence, () => null, () => null, null, H.Time,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RightsCopyService>.Instance);
        await reloaded.LoadAsync(CopyHarness.Ct);
        var stored = reloaded.FindOperation(op.Id).ShouldNotBeNull();
        (stored.Operation.Request.Source, stored.Operation.Request.Mode, stored.Operation.Request.What).ShouldBe((t, CopyMode.Replace, CopyWhat.Grants));
        stored.Operation.Request.TargetUsers.ShouldBe([u]);
        stored.Operation.Request.ScopeTranslation.ShouldBe(op.Request.ScopeTranslation);
        stored.Operation.Applied.Single().Grants.Single().After!.Permission.Value.ShouldBe("operate.devices.view");
        stored.Given.ShouldHaveSingleItem();

        var json = CopyJson.Applied(stored);
        CopyJson.Applied(json).Applied.Single().User.ShouldBe(u);
        reloaded.Dispose();
    }

    [Fact]
    public async Task RGT_U_069_Undo_reverts_only_the_operation_entries()
    {
        var t = _h.Template("template", "operate.devices.view");
        var u = _h.NewUser("u");
        var v = _h.NewUser("v");
        await H.Give(u, Harness.Grant(u, "alarms.view"));
        var op = await _h.CopyAsync(CopyHarness.Request(t, [u]));
        await H.Give(v, Harness.Grant(v, "operate.events.view"));
        _h.Versions.Append(op.ConfigVersion, new AppliedEntry(new ConfigObjectRef("rights.grants", v.Value), EntryOperation.Create, 1, null,
            Internal.Configuration.GrantsObjectType.ToContent(_h.GrantsOf(v))));

        var undo = (await _h.Copy.UndoAsync(op.Id, _h.Actor, CopyHarness.Ct)).Value;

        _h.GrantsOf(u).Select(g => g.Permission.Value).ShouldBe(["alarms.view"]);
        _h.GrantsOf(v).Select(g => g.Permission.Value).ShouldBe(["operate.events.view"]);
        _h.QuickEdit.Calls[^1].Entries.ShouldHaveSingleItem().Ref.Id.ShouldBe(u.Value);
        undo.UndoOf.ShouldBe(op.Id);
        _h.Copy.FindOperation(op.Id)!.Operation.UndoneBy.ShouldBe(undo.Id);
        (await _h.Copy.UndoAsync(op.Id, _h.Actor, CopyHarness.Ct)).Error.Code.Value.ShouldBe(RightsErrors.CopyAlreadyUndoneCode);
        (await _h.Copy.UndoAsync(Guid.NewGuid(), _h.Actor, CopyHarness.Ct)).Error.Code.Value.ShouldBe(RightsErrors.CopyNotFoundCode);
    }

    [Fact]
    public async Task RGT_U_070_Undo_conflicts_when_a_target_changed_since()
    {
        var t = _h.Template("template", "operate.devices.view");
        var u = _h.NewUser("u");
        var op = await _h.CopyAsync(CopyHarness.Request(t, [u]));
        await H.Give(u, [.. _h.GrantsOf(u), Harness.Grant(u, "alarms.view")]);

        var result = await _h.Copy.UndoAsync(op.Id, _h.Actor, CopyHarness.Ct);

        result.Error.Code.Value.ShouldBe(RightsErrors.CopyUndoConflictCode);
        result.Error.Args["users"].ShouldBe(1);
        _h.GrantsOf(u).Count.ShouldBe(2);
    }

    [Fact]
    public async Task RGT_U_071_Reapply_preview_uses_the_current_source_rights()
    {
        var t = _h.Template("template", "operate.devices.view");
        var u = _h.NewUser("u");
        var op = await _h.CopyAsync(CopyHarness.Request(t, [u]));
        await H.Give(t, [.. _h.GrantsOf(t), Harness.Grant(t, "operate.history.view")]);

        var preview = (await _h.Copy.PreviewReapplyAsync(op.Id, _h.Actor, CopyHarness.Ct)).Value;

        preview.Targets.Single().Grants.Select(g => (g.Kind, g.After!.Permission.Value)).ShouldBe([(DiffKind.Added, "operate.history.view")]);
        preview.Request.ShouldBe(op.Request);
    }

    [Fact]
    public async Task RGT_U_072_At_most_2000_targets()
    {
        var t = _h.Template("template", "operate.devices.view");
        var many = Enumerable.Range(0, RightsErrors.MaxCopyTargets + 1).Select(_ => UserId.New()).ToList();

        var tooMany = await _h.Copy.PreviewAsync(CopyHarness.Request(t, many), _h.Actor, CopyHarness.Ct);
        var limit = await _h.Copy.PreviewAsync(CopyHarness.Request(t, many[..RightsErrors.MaxCopyTargets]), _h.Actor, CopyHarness.Ct);

        tooMany.Error.Code.Value.ShouldBe(RightsErrors.CopyTooManyTargetsCode);
        tooMany.Error.Args["count"].ShouldBe(2001);
        limit.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task RGT_U_073_Compare_groups_grants_by_family()
    {
        var a = _h.NewUser("a");
        var b = _h.NewUser("b");
        await H.Give(a, Harness.Grant(a, "operate.devices.view"), Harness.Grant(a, "alarms.view"), Harness.Grant(a, "alarms.acknowledge"), Harness.Grant(a, "operate.*"));
        await H.Give(b, Harness.Grant(b, "operate.devices.view"), Harness.Grant(b, "alarms.view", new GrantScope(LocationsSubtree: [H.BuildingA])),
            Harness.Grant(b, "config.registry.view"));
        _h.Directory.Set(_h.Directory.Find(b)! with { Language = "ar" });

        var c = (await _h.Copy.CompareAsync(a, b, CopyHarness.Ct)).Value;

        c.Families.Select(f => f.Family).ShouldBe(["*", "configuration", "operation.alarms", "operation.devices"]);
        var rows = c.Families.SelectMany(f => f.Permissions).ToDictionary(p => p.Permission.Value, p => p.Kind);
        rows["operate.devices.view"].ShouldBe(ComparisonKind.Identical);
        rows["alarms.view"].ShouldBe(ComparisonKind.Different);
        rows["alarms.acknowledge"].ShouldBe(ComparisonKind.OnlyInA);
        rows["config.registry.view"].ShouldBe(ComparisonKind.OnlyInB);
        c.Fields.ShouldBe([new FieldDiff("language", "en", "ar")]);
        (await _h.Copy.CompareAsync(a, UserId.New(), CopyHarness.Ct)).Error.Code.Value.ShouldBe(RightsErrors.CopySourceUnknownCode);
    }

    [Fact]
    public async Task RGT_U_087_Directory_mapping_merges_template_grants_with_directory_source()
    {
        var t = _h.Template("template", "operate.devices.view", "alarms.view");
        var u = _h.NewUser("u");
        var manual = Harness.Grant(u, "alarms.view");
        await H.Give(u, manual);
        var provider = Guid.NewGuid();

        var added = (await _h.Copy.ApplyTemplateAsync(u, t, provider, "CN=Guards", true, CopyHarness.Ct)).Value;
        var again = (await _h.Copy.ApplyTemplateAsync(u, t, provider, "CN=Guards", true, CopyHarness.Ct)).Value;

        (added, again).ShouldBe((1, 0));
        _h.GrantsOf(u).Single(g => g.Permission.Value == "alarms.view").ShouldBe(manual);
        _h.GrantsOf(u).Single(g => g.Permission.Value == "operate.devices.view").Source.ShouldBe(new GrantSource.DirectoryMapping(provider, "CN=Guards", t));
        (await _h.Copy.ApplyTemplateAsync(u, UserId.New(), provider, "CN=Guards", true, CopyHarness.Ct)).Error.Code.Value.ShouldBe(RightsErrors.CopySourceUnknownCode);
    }

    [Fact]
    public async Task RGT_U_087_Directory_mapping_target_applies_the_template_and_sets_the_mapped_groups()
    {
        var t = _h.Template("template", "operate.devices.view");
        var u = _h.NewUser("u");
        var other = _h.NewUser("other");
        var night = await _h.GroupAsync(other);
        var day = await _h.GroupAsync(u, other);
        var target = new Watchpoint.Rights.Internal.Adapters.DirectoryMappingTarget(_h.Copy, _h.Groups);
        var provider = Guid.NewGuid();

        (await target.ApplyAsync(new DirectoryMappingRequest(u, provider, t, "CN=Night", [night], [day]), CopyHarness.Ct)).IsSuccess.ShouldBeTrue();

        _h.GrantsOf(u).Single().Source.ShouldBe(new GrantSource.DirectoryMapping(provider, "CN=Night", t));
        _h.Groups.Get(night).Value.Members.ShouldBe([other, u]);
        _h.Groups.Get(day).Value.Members.ShouldBe([other]);

        // Idempotent; a group deleted since the mapping was written is reported, the others are still set.
        var version = _h.Groups.Get(night).Value.Version;
        var gone = UserGroupId.New();
        var result = await target.ApplyAsync(new DirectoryMappingRequest(u, provider, null, null, [night, gone], []), CopyHarness.Ct);
        result.Error.Code.Value.ShouldBe("rights.group.not_found");
        _h.Groups.Get(night).Value.Version.ShouldBe(version);
    }

    [Fact]
    public async Task RGT_U_141_Mapped_grants_follow_the_mapping_and_no_other_grant_does()
    {
        var guards = _h.Template("guards", "operate.devices.view", "alarms.view");
        var night = _h.Template("night", "alarms.view", "alarms.acknowledge");
        var u = _h.NewUser("u");
        await H.Give(u, Harness.Grant(u, "config.registry.view"));
        var provider = Guid.NewGuid();
        string[] Permissions() => [.. _h.GrantsOf(u).Select(g => g.Permission.Value).Order(StringComparer.Ordinal)];
        await _h.Copy.ApplyTemplateAsync(u, guards, provider, "CN=Guards", true, CopyHarness.Ct);
        Permissions().ShouldBe(["alarms.view", "config.registry.view", "operate.devices.view"]);

        // The directory named the groups in part: only added.
        (await _h.Copy.ApplyTemplateAsync(u, night, provider, "CN=Night", false, CopyHarness.Ct)).Value.ShouldBe(1);
        Permissions().ShouldBe(["alarms.acknowledge", "alarms.view", "config.registry.view", "operate.devices.view"]);

        // Another mapping, or a template that changed.
        (await _h.Copy.ApplyTemplateAsync(u, night, provider, "CN=Night", true, CopyHarness.Ct)).Value.ShouldBe(1);
        Permissions().ShouldBe(["alarms.acknowledge", "alarms.view", "config.registry.view"]);

        // None any more, also when the user has another provider now.
        (await _h.Copy.ApplyTemplateAsync(u, null, Guid.NewGuid(), string.Empty, true, CopyHarness.Ct)).Value.ShouldBe(2);
        Permissions().ShouldBe(["config.registry.view"]);
    }

    [Fact]
    public async Task RGT_U_146_A_template_that_was_deleted_gives_nothing_any_more()
    {
        var guards = _h.Template("guards", "operate.devices.view", "alarms.view");
        var u = _h.NewUser("u");
        await H.Give(u, Harness.Grant(u, "config.registry.view"));
        var provider = Guid.NewGuid();
        await _h.Copy.ApplyTemplateAsync(u, guards, provider, "CN=Guards", true, CopyHarness.Ct);
        _h.GrantsOf(u).Count.ShouldBe(3);
        _h.Directory.Delete(guards);

        // The directory named the groups in part: nothing is taken away.
        (await _h.Copy.ApplyTemplateAsync(u, guards, provider, "CN=Guards", false, CopyHarness.Ct)).Error.Code.Value.ShouldBe(RightsErrors.CopySourceUnknownCode);
        _h.GrantsOf(u).Count.ShouldBe(3);

        (await _h.Copy.ApplyTemplateAsync(u, guards, provider, "CN=Guards", true, CopyHarness.Ct)).Error.Code.Value.ShouldBe(RightsErrors.CopySourceUnknownCode);
        _h.GrantsOf(u).Single().Permission.Value.ShouldBe("config.registry.view");
    }

    [Fact]
    public async Task RGT_U_142_Out_of_a_group_that_was_deleted_is_no_failure()
    {
        var u = _h.NewUser("u");
        var day = await _h.GroupAsync(u);
        var target = new Watchpoint.Rights.Internal.Adapters.DirectoryMappingTarget(_h.Copy, _h.Groups);

        var result = await target.ApplyAsync(new DirectoryMappingRequest(u, Guid.NewGuid(), null, null, [], [UserGroupId.New(), day]), CopyHarness.Ct);

        result.IsSuccess.ShouldBeTrue();
        _h.Groups.Get(day).Value.Members.ShouldBeEmpty();
    }

    [Fact]
    public async Task RGT_U_088_Copy_and_undo_are_audited()
    {
        var t = _h.Template("template", "operate.devices.view");
        var u = _h.NewUser("u");
        var op = await _h.CopyAsync(CopyHarness.Request(t, [u]) with { Reason = "night shift" });
        await _h.Copy.UndoAsync(op.Id, _h.Actor, CopyHarness.Ct);

        _h.Audit.Records.Select(r => r.Action.Value).ShouldBe(["rights.copyApplied", "rights.copyUndone"]);
        var applied = _h.Audit.Records[0];
        applied.Actor.Id.ShouldBe(_h.Actor.Value);
        applied.Reason.ShouldBe("night shift");
        applied.Objects.Select(o => o.Id).ShouldBe([t.Value, u.Value]);
        applied.Details!.Value.GetProperty("operationId").GetString().ShouldBe(op.Id.ToString("D"));
        applied.Details!.Value.GetProperty("added").GetInt32().ShouldBe(1);
    }

    [Fact]
    public async Task RGT_U_089_Preview_of_500_targets_with_50_grants_takes_less_than_2_seconds()
    {
        var t = _h.TemplateWith("template", [.. Enumerable.Range(1, 50).Select(i => ("operate.devices.view", (GrantScope?)new GrantScope(Devices: [TestIds.Device(1000 + i)])))]);
        var targets = Enumerable.Range(0, 500).Select(i => _h.NewUser("u" + i)).ToList();
        await _h.PreviewAsync(CopyHarness.Request(t, targets[..5]));

        var watch = Stopwatch.StartNew();
        var preview = await _h.PreviewAsync(CopyHarness.Request(t, targets));
        watch.Stop();

        preview.TotalAdded.ShouldBe(500 * 50);
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task RGT_U_061_Preview_and_apply_need_rights_edit_and_the_same_actor()
    {
        var t = _h.Template("template", "operate.devices.view");
        var u = _h.NewUser("u");
        var nobody = _h.NewUser("nobody");

        (await _h.Copy.PreviewAsync(CopyHarness.Request(t, [u]), nobody, CopyHarness.Ct)).Error.Code.Value.ShouldBe(RightsErrors.EscalationDeniedCode);
        var preview = await _h.PreviewAsync(CopyHarness.Request(t, [u]));
        (await _h.Copy.ApplyAsync(preview.PreviewId, _h.Admin, null, CopyHarness.Ct)).Error.Code.Value.ShouldBe("common.forbidden");
        (await _h.Copy.PreviewAsync(CopyHarness.Request(UserId.New(), [u]), _h.Actor, CopyHarness.Ct)).Error.Code.Value.ShouldBe(RightsErrors.CopySourceUnknownCode);
    }

    [Fact]
    public async Task RGT_U_068_In_memory_persistence_keeps_operations()
    {
        var p = new InMemoryRightsPersistence();
        var op = new StoredOperation(new CopyOperation(Guid.NewGuid(), CopyHarness.Request(UserId.New()), UserId.New(), H.Now, 1, [], null, null), []);
        await p.SaveOperationAsync(op, CopyHarness.Ct);
        (await p.LoadOperationsAsync(CopyHarness.Ct)).ShouldBe([op]);
    }
}
