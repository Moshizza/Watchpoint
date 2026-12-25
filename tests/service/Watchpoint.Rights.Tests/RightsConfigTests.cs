using System.Text.Json;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Configuration;
using Watchpoint.Scheduling.Contracts;
using Watchpoint.Testing.Scheduling;
using Xunit;

namespace Watchpoint.Rights.Tests;

/// <summary>The <c>rights.userGroup</c> and <c>rights.grants</c> documents and their applier (spec CFG §4, T3.02b2).</summary>
[Trait("layer", "U")]
[Trait("spec", "CFG")]
public sealed class RightsConfigTests : IDisposable
{
    private readonly CopyHarness _h = new();

    private Harness H => _h.H;

    [Fact]
    public async Task CFG_U_088_A_user_group_document_holds_the_group_and_refers_to_its_users()
    {
        var types = new Types();
        var type = new UserGroupObjectType(_h.Groups, H.Users, types);
        var member = _h.NewUser("member");
        var manager = _h.NewUser("manager");
        var json = Json($$"""{"name":{"default":"Guards","translations":{"fr":"Gardiens"} },"description":"Night","members":["{{member.Value}}"],"managers":["{{manager.Value}}"]}""");
        var group = UserGroupObjectType.Read(Guid.CreateVersion7(), 3, json)!;

        group.Name.Resolve("fr").ShouldBe("Gardiens");
        group.Members.ShouldBe([member]);
        JsonElement.DeepEquals(UserGroupObjectType.Document(group).Content, json).ShouldBeTrue();

        // Without identity.user documents the type looks the users up itself; with them, CFG checks the references against the draft.
        type.GetReferences(json).ShouldBeEmpty();
        var unknown = Json($$"""{"name":{"default":"Guards"},"members":["{{member.Value}}","{{Guid.CreateVersion7()}}"]}""");
        var draft = new DraftEntry(Guid.NewGuid(), new ConfigObjectRef(UserGroupObjectType.TypeName, group.Id.Value), EntryOperation.Create, null, unknown, default);
        (await type.ValidateAsync(draft, null!, CopyHarness.Ct)).Single().Code.ShouldBe(ConfigurationErrors.ReferenceMissing);
        types.Users = type;
        (await type.ValidateAsync(draft, null!, CopyHarness.Ct)).ShouldBeEmpty();
        type.GetReferences(json).ShouldBe([new ConfigObjectRef("identity.user", member.Value), new ConfigObjectRef("identity.user", manager.Value)]);
        type.PermissionFor(ConfigAccess.Edit).Value.ShouldBe("config.users.edit");

        var bad = new DraftEntry(Guid.NewGuid(), new ConfigObjectRef(UserGroupObjectType.TypeName, group.Id.Value), EntryOperation.Create, null, Json("""{"name":{"default":"x","translations":{"fr":3}}}"""), default);
        (await type.ValidateAsync(bad, null!, CopyHarness.Ct)).Single().Code.ShouldBe("common.value.invalid_format");
        (await type.ValidateAsync(bad with { Content = json }, null!, CopyHarness.Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task RGT_U_095_Grants_report_their_calendars_by_user_and_hold_them_while_they_are_published()
    {
        var usage = new FakeCalendarUsage("office", "night");
        var calendars = new GrantCalendars(H.Store, _h.Directory, usage);
        var applier = new RightsConfigApplier(H.Store, _h.Groups, H.Persistence, _h.Guard, H.Time, () => _h.Versions, calendars);
        var guard = _h.NewUser("Night guard");
        await H.Give(guard, Harness.Grant(guard, "alarms.view", schedule: "office"), Harness.Grant(guard, "alarms.mute", schedule: "office"), Harness.Grant(guard, "alarms.acknowledge"));
        await H.Give(UserId.New(), Harness.Grant(guard, "alarms.view", schedule: "left-behind"));

        // One use per user and calendar; what a deleted account left behind does not count.
        (await calendars.GetReferencesAsync(CopyHarness.Ct)).ShouldBe([new CalendarReference("office", "rights.grants", guard.Value, "Night guard", "config.rights.view")]);
        var entry = Entry(GrantsObjectType.TypeName, guard.Value, EntryOperation.Update, GrantsObjectType.ToContent([Harness.Grant(guard, "alarms.view", schedule: "night")]));
        calendars.ReferencesIn(entry).Single().Calendar.ShouldBe("night");
        calendars.ReferencesIn(entry with { Ref = new ConfigObjectRef("rights.userGroup", guard.Value) }).ShouldBeEmpty();

        // From the prepare to the abort or complete.
        var context = new ConfigApplyContext(_h.Admin, ChangeSetId.New(), 1, null);
        (await applier.PrepareApplyAsync([entry], null!, null!, context, CopyHarness.Ct)).IsSuccess.ShouldBeTrue();
        usage.Open.ShouldBe(1);
        await applier.AbortApplyAsync(context, CopyHarness.Ct);
        usage.Open.ShouldBe(0);

        // The calendar went after the draft was checked: refused, and the direct writes go on.
        usage.Calendars.Remove("night");
        var refused = (await applier.PrepareApplyAsync([entry], null!, null!, context, CopyHarness.Ct)).Error;
        (refused.Code.Value, refused.Kind, refused.Args["calendar"]).ShouldBe((RightsErrors.CalendarUnknownCode, ErrorKind.Conflict, (object?)"night"));
        await H.Store.ReplaceAsync(guard, [], CopyHarness.Ct);
    }

    [Fact]
    public async Task CFG_U_089_Groups_and_grants_take_effect_after_the_commit_and_direct_writes_wait()
    {
        var target = _h.NewUser("target");
        var group = Guid.CreateVersion7();
        var context = new ConfigApplyContext(_h.Admin, ChangeSetId.New(), 1, null);
        DraftEntry[] entries =
        [
            Entry(UserGroupObjectType.TypeName, group, EntryOperation.Create, Json($$"""{"name":{"default":"Guards"},"members":["{{target.Value}}"],"managers":[]}""")),
            Entry(GrantsObjectType.TypeName, target.Value, EntryOperation.Create, GrantsObjectType.ToContent([Harness.Grant(target, "operate.devices.view")])),
        ];

        var applied = (await _h.Applier.PrepareApplyAsync(entries, null!, null!, context, CopyHarness.Ct)).Value;
        _h.Groups.Get(UserGroupId.From(group)).IsSuccess.ShouldBeFalse();
        _h.GrantsOf(target).ShouldBeEmpty();
        var direct = _h.Groups.SetDirectoryMembershipAsync(_h.Actor, [UserGroupId.From(group)], [], CopyHarness.Ct);
        var replace = H.Store.ReplaceAsync(_h.Actor, [], CopyHarness.Ct);
        direct.IsCompleted.ShouldBeFalse();
        replace.IsCompleted.ShouldBeFalse();

        await _h.Applier.CompleteApplyAsync(applied, context, CopyHarness.Ct);
        (await direct).ShouldBeEmpty("the group exists for the write that waited");
        await replace;
        _h.Groups.Get(UserGroupId.From(group)).Value.Members.ShouldBe([target, _h.Actor]);
        _h.GrantsOf(target).Single().Permission.Value.ShouldBe("operate.devices.view");
        applied.Select(a => a.NewVersion).ShouldBe([1L, GrantsObjectType.VersionOf(_h.GrantsOf(target))]);

        // Refused (the second entry gives the actor rights they do not hold) or aborted: nothing is left and the direct writes go on.
        var actor = context with { Actor = _h.Actor, ChangeSet = ChangeSetId.New() };
        var delete = Entry(UserGroupObjectType.TypeName, group, EntryOperation.Delete, null);
        var other = _h.NewUser("other");
        (await _h.Applier.PrepareApplyAsync([delete, Entry(GrantsObjectType.TypeName, other.Value, EntryOperation.Create,
            GrantsObjectType.ToContent([Harness.Grant(other, "config.approve")]))], null!, null!, actor, CopyHarness.Ct)).Error.Code.Value.ShouldBe(RightsErrors.EscalationDeniedCode);
        var aborted = context with { ChangeSet = ChangeSetId.New() };
        (await _h.Applier.PrepareApplyAsync([Entry(GrantsObjectType.TypeName, target.Value, EntryOperation.Delete, null)], null!, null!, aborted, CopyHarness.Ct)).IsSuccess.ShouldBeTrue();
        await _h.Applier.AbortApplyAsync(aborted, CopyHarness.Ct);
        _h.Groups.Get(UserGroupId.From(group)).IsSuccess.ShouldBeTrue();
        _h.GrantsOf(target).Count.ShouldBe(1);
        (await _h.Groups.SetDirectoryMembershipAsync(_h.Actor, [], [UserGroupId.From(group)], CopyHarness.Ct)).ShouldBeEmpty();
        await H.Store.ReplaceAsync(target, [], CopyHarness.Ct);
    }

    [Fact]
    public async Task CFG_U_090_The_version_of_grants_changes_with_every_edit()
    {
        var type = new GrantsObjectType(H.Store, H.Catalogue, (_, _) => true, _ => false);
        var named = Guid.CreateVersion7();
        type.NamedBy(named).ShouldBe(new ConfigObjectRef("identity.user", named), "the grants of a user go by the name of the user");
        var user = _h.NewUser("user");
        var a = Harness.Grant(user, "operate.devices.view");
        var b = Harness.Grant(user, "alarms.view");
        await H.Store.ReplaceAsync(user, [a, b], CopyHarness.Ct);
        var before = (await type.LoadAsync(user.Value, CopyHarness.Ct))!.Version;

        // As many grants as before, but not the same: another version.
        await H.Store.ReplaceAsync(user, [a, Harness.Grant(user, "alarms.mute")], CopyHarness.Ct);
        (await type.LoadAsync(user.Value, CopyHarness.Ct))!.Version.ShouldNotBe(before);

        // The database gives them back in any order.
        await H.Store.ReplaceAsync(user, [b, a], CopyHarness.Ct);
        (await type.LoadAsync(user.Value, CopyHarness.Ct))!.Version.ShouldBe(before);
        before.ShouldBeInRange(1, 1L << 52);

        var listed = new List<Guid>();
        await foreach (var document in type.ListAsync(new ConfigListQuery(), CopyHarness.Ct))
        {
            listed.Add(document.Ref.Id);
        }

        listed.ShouldContain(user.Value);
        listed.ShouldBe(listed.Order());
        (await type.ValidateAsync(Entry(GrantsObjectType.TypeName, user.Value, EntryOperation.Delete, null), null!, CopyHarness.Ct)).ShouldBeEmpty("taking all grants away is allowed");
    }

    [Fact]
    public async Task CFG_U_091_Nobody_names_someone_else_as_the_creator_of_a_grant()
    {
        var user = _h.NewUser("user");
        var other = _h.NewUser("other");
        var forged = Harness.Grant(user, "operate.devices.view") with { CreatedBy = other, CreatedAt = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero) };
        var reference = new ConfigObjectRef(GrantsObjectType.TypeName, user.Value);

        (await _h.QuickEdit.ApplyAsync([new EntryRequest(reference, EntryOperation.Create, null, GrantsObjectType.ToContent([forged]))], _h.Admin, null, CopyHarness.Ct)).IsSuccess.ShouldBeTrue();
        var stored = _h.GrantsOf(user).Single();
        (stored.CreatedBy, stored.CreatedAt).ShouldBe((_h.Admin, H.Time.GetUtcNow()));

        // Someone else takes it away and brings it back later (a rollback): it is still the first publisher's grant.
        var publisher = _h.NewUser("publisher", admin: true);
        (await _h.QuickEdit.ApplyAsync([new EntryRequest(reference, EntryOperation.Delete, GrantsObjectType.VersionOf([stored]), null)], publisher, null, CopyHarness.Ct)).IsSuccess.ShouldBeTrue();
        H.Time.Advance(TimeSpan.FromHours(1));
        (await _h.QuickEdit.ApplyAsync([new EntryRequest(reference, EntryOperation.Create, null, GrantsObjectType.ToContent([stored]))], publisher, null, CopyHarness.Ct)).IsSuccess.ShouldBeTrue();
        (_h.GrantsOf(user).Single().CreatedBy, _h.GrantsOf(user).Single().CreatedAt).ShouldBe((_h.Admin, stored.CreatedAt));

        // The same id with another content, or another creator, is a new grant.
        var widened = stored with { Permission = PermissionCode.FromTrusted("alarms.view") };
        (await _h.QuickEdit.ApplyAsync([new EntryRequest(reference, EntryOperation.Update, GrantsObjectType.VersionOf([stored]), GrantsObjectType.ToContent([widened]))], publisher, null, CopyHarness.Ct)).IsSuccess.ShouldBeTrue();
        (_h.GrantsOf(user).Single().CreatedBy, _h.GrantsOf(user).Single().CreatedAt).ShouldBe((publisher, H.Time.GetUtcNow()));
    }

    public void Dispose() => _h.Dispose();

    /// <summary>A registry that has <c>identity.user</c> once <see cref="Users"/> is set.</summary>
    private sealed class Types : IConfigObjectTypeRegistry
    {
        public IConfigurableObjectType? Users { get; set; }

        public IReadOnlyList<IConfigurableObjectType> All => Users is { } users ? [users] : [];

        public void Register(IConfigurableObjectType type) => throw new NotSupportedException();

        public IConfigurableObjectType? Find(string name) => name == "identity.user" ? Users : null;
    }

    /// <summary>An entry made on top of the object as it is now.</summary>
    private DraftEntry Entry(string type, Guid id, EntryOperation operation, JsonElement? content) => new(Guid.NewGuid(), new ConfigObjectRef(type, id), operation,
        operation == EntryOperation.Create ? null
            : type == GrantsObjectType.TypeName ? GrantsObjectType.VersionOf(_h.GrantsOf(UserId.From(id)))
            : _h.Groups.Get(UserGroupId.From(id)).Value.Version, content, default);

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
