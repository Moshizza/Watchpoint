using Shouldly;
using Watchpoint.Configuration.Adapters;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Testing;
using Xunit;
using static Watchpoint.Configuration.Tests.ConfigHarness;

namespace Watchpoint.Configuration.Tests;

[Trait("layer", "U")]
[Trait("spec", "CFG")]
public sealed class LockTests
{
    private const string Synoptic = "synoptics.synoptic";
    private const string SynopticJson = """{"name":"Ground floor","layers":[]}""";
    private static readonly CancellationToken _ct = CancellationToken.None;

    private static ConfigHarness NewHarness()
    {
        var h = new ConfigHarness(
            null,
            true,
            new DocumentObjectType(
                new ObjectTypeDefinition(Synoptic, "Synoptics", Permissions("config.synoptics"), """{"type":"object","required":["name"],"properties":{"name":{"type":"string"},"layers":{"type":"array"}}}""", [])
                {
                    SupportsSoftLock = true,
                },
                new FakeSource()));
        return h;
    }

    [Fact]
    public async Task CFG_U_124_Maintenance_and_enabled_of_a_device_pass_the_lock_of_somebody_else()
    {
        var h = NewHarness();
        h.Source.Put("registry.server", Id(1), 1, "{}");
        h.Source.Put("registry.location", Id(2), 1, "{}");
        string Device(bool maintenance, bool enabled, string attributes = "{}") =>
            $$"""{"type":"ac.door@1.0.0","serverId":"{{Id(1)}}","locationId":"{{Id(2)}}","enabled":{{(enabled ? "true" : "false")}},"maintenance":{{(maintenance ? "true" : "false")}},"attributes":{{attributes}}}""";
        var door = Ref("registry.device", 3);
        h.Source.Put(door.Type, door.Id, 4, Device(false, true));
        (await h.Locks.AcquireAsync(door, Bob, _ct)).ShouldBeSuccess();
        EntryRequest Edit(string content) => new(door, EntryOperation.Update, 4, Doc(content));

        (await h.Quick.ApplyAsync([Edit(Device(true, false))], Alice, null, _ct)).ShouldBeSuccess().Status.ShouldBe(QuickEditStatus.Published);

        // Anything else with it, or an edit in a draft, waits for the lock.
        (await h.Quick.ApplyAsync([Edit(Device(true, true, """{"fps":{"k":"int","v":1}}"""))], Alice, null, _ct)).ShouldFailWith("config.lock.held_by");
        (await h.Quick.ApplyAsync([Edit(Device(true, true).Replace(",\"attributes\":{}", "", StringComparison.Ordinal))], Alice, null, _ct)).ShouldFailWith("config.lock.held_by");
        (await h.Quick.ApplyAsync([new EntryRequest(door, EntryOperation.Delete, 4, null)], Alice, null, _ct)).ShouldFailWith("config.lock.held_by");
        var draft = await h.NewDraftAsync();
        (await h.Drafts.SetEntryAsync(draft.Id, Alice, draft.Version, Edit(Device(true, true)), _ct)).ShouldFailWith("config.lock.held_by");
    }

    [Fact]
    public async Task CFG_U_051_A_soft_lock_is_acquired_renewed_expires_and_is_released()
    {
        var h = NewHarness();
        var obj = Ref(Synoptic, 1);
        var start = h.Time.GetUtcNow();

        var taken = (await h.Locks.AcquireAsync(obj, Alice, _ct)).Value;
        taken.User.ShouldBe(Alice);
        taken.Ref.ShouldBe(obj);
        taken.AcquiredAt.ShouldBe(start);
        taken.ExpiresAt.ShouldBe(start.AddMinutes(30));
        (await h.Locks.GetAsync(obj, _ct)).ShouldBe(taken);

        // The holder renews it: the lock keeps its id and start. Taken again it keeps its start (CFG-U-156).
        h.Time.Advance(TimeSpan.FromMinutes(20));
        var renewed = (await h.Locks.RenewAsync(taken.Id, _ct)).Value;
        renewed.Id.ShouldBe(taken.Id);
        renewed.AcquiredAt.ShouldBe(start);
        renewed.ExpiresAt.ShouldBe(start.AddMinutes(50));
        h.Time.Advance(TimeSpan.FromMinutes(10));
        var again = (await h.Locks.AcquireAsync(obj, Alice, _ct)).Value;
        again.AcquiredAt.ShouldBe(start);
        again.ExpiresAt.ShouldBe(start.AddMinutes(60));

        // Someone else cannot take it while it lasts.
        (await h.Locks.AcquireAsync(obj, Bob, _ct)).ShouldFailWith("config.lock.held_by");

        // Not renewed for 30 minutes: it expires, cannot be renewed any more, and someone else can take it.
        h.Time.Advance(TimeSpan.FromMinutes(31));
        (await h.Locks.GetAsync(obj, _ct)).ShouldBeNull();
        (await h.Locks.RenewAsync(again.Id, _ct)).ShouldFailWith("config.lock.not_found");
        var bobs = (await h.Locks.AcquireAsync(obj, Bob, _ct)).Value;
        bobs.Id.ShouldNotBe(taken.Id);

        // Released: gone; releasing again does nothing.
        await h.Locks.ReleaseAsync(bobs.Id, _ct);
        (await h.Locks.GetAsync(obj, _ct)).ShouldBeNull();
        await h.Locks.ReleaseAsync(bobs.Id, _ct);
        (await h.Locks.RenewAsync(bobs.Id, _ct)).ShouldFailWith("config.lock.not_found");

        // Only types that support soft locks, and only for users who may edit them.
        (await h.Locks.AcquireAsync(Ref("registry.tag", 2), Alice, _ct)).ShouldFailWith("config.lock.not_supported");
        h.Authorizer.Denied.Add((Bob, "config.synoptics.edit"));
        (await h.Locks.AcquireAsync(obj, Bob, _ct)).ShouldFailWith("common.forbidden");
    }

    [Fact]
    public async Task CFG_U_156_The_holder_taking_a_lock_again_gets_a_new_id_and_the_old_one_does_nothing_and_says_so()
    {
        var h = NewHarness();
        var obj = Ref(Synoptic, 1);
        var first = (await h.Locks.AcquireAsync(obj, Alice, _ct)).Value;

        var second = (await h.Locks.AcquireAsync(obj, Alice, _ct)).Value;

        second.Id.ShouldNotBe(first.Id);
        second.AcquiredAt.ShouldBe(first.AcquiredAt);

        // A release or renewal of the first window arrives late: the lock of the second one stays as it is.
        (await h.Locks.ReleaseAsync(first.Id, _ct)).ShouldBeFalse();
        (await h.Locks.RenewAsync(first.Id, _ct)).ShouldFailWith("config.lock.not_found");
        (await h.Locks.GetAsync(obj, _ct)).ShouldBe(second);
        (await h.Locks.RenewAsync(second.Id, _ct)).Value.Id.ShouldBe(second.Id);
        (await h.Locks.ReleaseAsync(second.Id, _ct)).ShouldBeTrue();
        (await h.Locks.GetAsync(obj, _ct)).ShouldBeNull();
    }

    [Fact]
    public async Task CFG_U_052_Editing_an_object_someone_else_has_locked_is_refused_with_who_and_since()
    {
        var h = NewHarness();
        var obj = Ref(Synoptic, 1);
        var held = (await h.Locks.AcquireAsync(obj, Alice, _ct)).Value;
        var bobsDraft = await h.NewDraftAsync(Bob);

        var refused = await h.Drafts.SetEntryAsync(bobsDraft.Id, Bob, bobsDraft.Version, new EntryRequest(obj, EntryOperation.Create, null, Doc(SynopticJson)), _ct);

        refused.ShouldFailWith("config.lock.held_by");
        refused.Error.Args["user"].ShouldBe(Alice.Value);
        refused.Error.Args["since"].ShouldBe(held.AcquiredAt);
        (await h.Drafts.GetAsync(bobsDraft.Id, Bob, _ct)).Value.Entries.ShouldBeEmpty();

        // Bulk paths (imports) are refused the same way.
        (await h.Drafts.AddEntriesAsync(bobsDraft.Id, Bob, bobsDraft.Version, [new EntryRequest(obj, EntryOperation.Create, null, Doc(SynopticJson))], true, _ct))
            .ShouldFailWith("config.lock.held_by");

        // The holder edits; others may still view the object.
        var alicesDraft = await h.NewDraftAsync(Alice);
        (await h.Drafts.SetEntryAsync(alicesDraft.Id, Alice, alicesDraft.Version, new EntryRequest(obj, EntryOperation.Create, null, Doc(SynopticJson)), _ct)).ShouldBeSuccess();
        (await h.Drafts.GetObjectAsync(bobsDraft.Id, Bob, obj, _ct)).ShouldBeSuccess();

        // Once released, Bob edits too.
        await h.Locks.ReleaseAsync(held.Id, _ct);
        (await h.Drafts.SetEntryAsync(bobsDraft.Id, Bob, bobsDraft.Version, new EntryRequest(obj, EntryOperation.Create, null, Doc(SynopticJson)), _ct)).ShouldBeSuccess();
    }

    [Fact]
    public async Task CFG_U_053_An_administrator_breaks_a_lock_with_the_permission_and_a_reason()
    {
        var h = NewHarness();
        var obj = Ref(Synoptic, 1);
        var admin = Watchpoint.Testing.Ids.TestIds.User(9);
        await h.Locks.AcquireAsync(obj, Alice, _ct);

        h.Authorizer.Denied.Add((Bob, "config.locks.break"));
        (await h.Locks.BreakAsync(obj, Bob, "Alice is on holiday", _ct)).ShouldFailWith("common.forbidden");
        (await h.Locks.BreakAsync(obj, admin, " ", _ct)).ShouldFailWith("common.value.required");
        (await h.Locks.GetAsync(obj, _ct)).ShouldNotBeNull();

        h.Audit.Others.ShouldBeEmpty();
        (await h.Locks.BreakAsync(obj, admin, "Alice is on holiday", _ct)).ShouldBeSuccess();
        var audited = h.Audit.Others.ShouldHaveSingleItem();
        (audited.What, audited.Actor, audited.Detail, audited.Objects.Single()).ShouldBe(("lockBroken", admin, "Alice is on holiday " + Alice.Value, obj));

        (await h.Locks.GetAsync(obj, _ct)).ShouldBeNull();
        (await h.Locks.AcquireAsync(obj, Bob, _ct)).ShouldBeSuccess();
        await h.Locks.ReleaseAsync((await h.Locks.GetAsync(obj, _ct))!.Id, _ct);
        (await h.Locks.BreakAsync(obj, admin, "again", _ct)).ShouldFailWith("config.lock.not_found");
    }

    [Fact]
    public async Task CFG_U_054_Lock_changes_are_broadcast()
    {
        var h = NewHarness();
        var obj = Ref(Synoptic, 1);
        var admin = Watchpoint.Testing.Ids.TestIds.User(9);

        var first = (await h.Locks.AcquireAsync(obj, Alice, _ct)).Value;
        await h.Locks.RenewAsync(first.Id, _ct);
        await h.Locks.ReleaseAsync(first.Id, _ct);
        var second = (await h.Locks.AcquireAsync(obj, Bob, _ct)).Value;
        await h.Locks.BreakAsync(obj, admin, "urgent fix", _ct);
        await h.Locks.AcquireAsync(obj, Alice, _ct);
        h.Time.Advance(TimeSpan.FromHours(1));
        await h.Locks.GetAsync(obj, _ct);

        h.Notifier.Changes.Select(c => c.Kind).ShouldBe([
            SoftLockChangeKind.Acquired, SoftLockChangeKind.Renewed, SoftLockChangeKind.Released,
            SoftLockChangeKind.Acquired, SoftLockChangeKind.Broken, SoftLockChangeKind.Acquired, SoftLockChangeKind.Expired,
        ]);
        h.Notifier.Changes.ShouldAllBe(c => c.Lock.Ref == obj);
        var broken = h.Notifier.Changes[4];
        broken.Lock.Id.ShouldBe(second.Id);
        broken.Lock.User.ShouldBe(Bob);
        broken.By.ShouldBe(admin);
        broken.Reason.ShouldBe("urgent fix");
        h.Notifier.Changes[6].Lock.User.ShouldBe(Alice);
    }
}
