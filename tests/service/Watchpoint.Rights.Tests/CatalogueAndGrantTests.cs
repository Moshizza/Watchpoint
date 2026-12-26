using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Documents;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Catalogue;
using Watchpoint.Rights.Internal.Copy;
using Watchpoint.Rights.Internal.Evaluation;
using Watchpoint.Rights.Internal.Storage;
using Xunit;

namespace Watchpoint.Rights.Tests;

/// <summary>Catalogue, patterns and grant validation (RGT §4, §5).</summary>
public sealed class CatalogueAndGrantTests
{
    [Fact]
    public void RGT_U_001_Catalogue_registers_and_regenerates_command_permissions()
    {
        using var h = new Harness();
        using var generator = new CommandPermissionGenerator(h.Types, h.Catalogue);
        h.Catalogue.Get(PermissionCode.FromTrusted("alarms.view")).IsSuccess.ShouldBeTrue();
        h.Catalogue.Get(PermissionCode.FromTrusted("commands.openable.open")).IsSuccess.ShouldBeFalse();

        h.Types.Add("ac.lock", Category.AccessControl, null, "openable.open");
        h.Types.RaiseChanged();
        var generated = h.Catalogue.Get(PermissionCode.FromTrusted("commands.openable.open")).Value;
        generated.ScopeKind.ShouldBe(PermissionScopeKind.Devices);
        generated.AllowedConstraints.ShouldContain(ConstraintKind.RequireFourEyes);

        h.Catalogue.Register(new PermissionDefinition(PermissionCode.FromTrusted("test.look"), "operation.video", "video", "l", "d", PermissionScopeKind.Devices, new HashSet<ConstraintKind>(), false));
        h.Catalogue.All.ShouldContain(d => d.Code.Value == "test.look");
        h.Catalogue.Get(PermissionCode.FromTrusted("nope.nothing")).Error.Code.Value.ShouldBe("rights.permission.unknown");
    }

    [Fact]
    public void VID_U_063_Video_has_its_permissions_and_only_playback_a_limit_to_the_past()
    {
        using var h = new Harness();
        var video = h.Catalogue.All.Where(d => d.Family == "operation.video").ToDictionary(d => d.Code.Value);
        video.Keys.ShouldBe(["video.live", "video.playback", "video.ptz", "video.export"], ignoreOrder: true);
        video.Values.ShouldAllBe(d => d.ScopeKind == PermissionScopeKind.Devices);

        var validator = new GrantValidator(new PermissionCatalogueAccess(h.Catalogue));
        var u = UserId.New();
        var day = new GrantConstraints(MaxLookback: TimeSpan.FromDays(1));
        validator.Validate([Harness.Grant(u, "video.playback", new GrantScope(Devices: [h.CameraA]), constraints: day)]).ShouldBeEmpty();
        validator.Validate([Harness.Grant(u, "video.live", constraints: day)]).Single().Code.Value.ShouldBe("rights.grant.constraint_not_allowed");
    }

    [Fact]
    public void RGT_U_142_The_ptz_priority_is_from_one_to_ten_and_the_highest_of_several_counts()
    {
        static GrantConstraints Ptz(int? priority) => new(PtzPriority: priority);
        using var h = new Harness();
        var validator = new GrantValidator(new PermissionCatalogueAccess(h.Catalogue));
        var u = UserId.New();
        string[] Problems(string permission, int priority) => [.. validator.Validate([Harness.Grant(u, permission, constraints: Ptz(priority))]).Select(e => e.Code.Value)];
        Problems("video.ptz", 1).ShouldBeEmpty();
        Problems("video.ptz", 10).ShouldBeEmpty();
        Problems("video.ptz", 0).ShouldBe(["rights.grant.constraint_value"]);
        Problems("video.ptz", 11).ShouldBe(["rights.grant.constraint_value"]);
        Problems("video.live", 5).ShouldBe(["rights.grant.constraint_not_allowed"]);

        RightsEvaluator.Combine(Ptz(8), Ptz(3)).PtzPriority.ShouldBe(8);
        RightsEvaluator.Combine(Ptz(3), Ptz(null)).PtzPriority.ShouldBe(5, "a grant without a number is one of 5");
        RightsEvaluator.Combine(Ptz(null), Ptz(null)).PtzPriority.ShouldBeNull();

        // It is stored, told apart from another one, and seen by the comparison and the copy of rights.
        RightsJson.Constraints(RightsJson.Constraints(Ptz(7))).ShouldBe(Ptz(7));
        RightsJson.Constraints("{}").PtzPriority.ShouldBeNull();
        GrantIdentity.CanonicalConstraints(Ptz(7)).ShouldNotBe(GrantIdentity.CanonicalConstraints(Ptz(8)));
        GrantIdentity.CanonicalConstraints(Ptz(null)).ShouldBe(GrantIdentity.CanonicalConstraints(GrantConstraints.None));
        CopyEngine.Relaxed(Ptz(null), Ptz(8)).ShouldBe(["PtzPriority"]);
        CopyEngine.Relaxed(Ptz(8), Ptz(null)).ShouldBeEmpty();
    }

    [Fact]
    public void RGT_U_002_Pattern_matching_exact_prefix_and_star()
    {
        using var h = new Harness();
        static PermissionCode P(string s) => PermissionCode.FromTrusted(s);
        h.Catalogue.Matches(P("commands.openable.*"), P("commands.openable.open")).ShouldBeTrue();
        h.Catalogue.Matches(P("commands.openable.*"), P("commands.lighting.on")).ShouldBeFalse();
        h.Catalogue.Matches(P("commands.openable.*"), P("commands.openableX.open")).ShouldBeFalse();
        h.Catalogue.Matches(P("alarms.view"), P("alarms.view")).ShouldBeTrue();
        h.Catalogue.Matches(P("alarms.view"), P("alarms.viewAll")).ShouldBeFalse();
        h.Catalogue.Matches(P("alarms.*"), P("alarms.view")).ShouldBeTrue();
    }

    [Fact]
    public void RGT_U_003_Validation_rejects_unknown_wrong_constraint_wrong_scope_and_duplicates()
    {
        using var h = new Harness();
        var validator = new GrantValidator(new PermissionCatalogueAccess(h.Catalogue));
        var u = UserId.New();
        validator.Validate([Harness.Grant(u, "alarms.view"), Harness.Grant(u, "operate.devices.view", new GrantScope(Devices: [h.DoorA1]))]).ShouldBeEmpty();

        validator.Validate([Harness.Grant(u, "nope.thing")]).Single().Code.Value.ShouldBe("rights.permission.unknown");
        validator.Validate([Harness.Grant(u, "alarms.acknowledge", constraints: new GrantConstraints(RequireReason: true))]).Single().Code.Value.ShouldBe("rights.grant.constraint_not_allowed");
        validator.Validate([Harness.Grant(u, "alarms.mute", new GrantScope(Devices: [h.DoorA1]))]).Single().Code.Value.ShouldBe("rights.grant.invalid_scope");
        validator.Validate([Harness.Grant(u, "operate.devices.view", new GrantScope(true, Servers: [h.Server1]))]).Single().Code.Value.ShouldBe("rights.grant.invalid_scope");
        validator.Validate([Harness.Grant(u, "alarms.view"), Harness.Grant(u, "alarms.view")]).Single().Code.Value.ShouldBe("rights.grant.duplicate");
        validator.Validate([Harness.Grant(u, "alarms.view", constraints: new GrantConstraints(ClientKinds: new HashSet<Watchpoint.Identity.Contracts.ClientKind>()))])
            .Single().Code.Value.ShouldBe("rights.grant.constraint_not_allowed");
    }
}
