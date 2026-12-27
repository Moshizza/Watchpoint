using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Escalation;
using Xunit;

namespace Watchpoint.Rights.Tests;

/// <summary>The grants beyond what their giver has now (spec RGT §10.1).</summary>
[Trait("layer", "U")]
[Trait("spec", "RGT")]
public sealed class BeyondGiverTests : IDisposable
{
    private const string Mute = "alarms.mute";
    private readonly Harness _h = new();
    private readonly EscalationGuard _guard;
    private readonly BeyondGiver _list;

    public BeyondGiverTests()
    {
        _guard = Guard(_h.Store);
        _list = new BeyondGiver(_h.Store, _guard);
    }

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task RGT_U_150_A_grant_its_giver_could_not_give_now_is_listed_with_the_reason()
    {
        var inA = new GrantScope(LocationsSubtree: [_h.BuildingA]);
        var giver = await GiverAsync(Harness.Grant(default, Mute, inA, constraints: new GrantConstraints(RequireReason: true)), Harness.Grant(default, "alarms.view", schedule: "office"));
        var former = _h.NewUser();
        var person = _h.NewUser();
        var reason = new GrantConstraints(RequireReason: true);
        RightGrant[] grants =
        [
            By(giver, Harness.Grant(person, Mute, new GrantScope(LocationsSubtree: [_h.Floor1]), constraints: reason)),
            By(giver, Harness.Grant(person, Mute, GrantScope.All, constraints: reason)),
            By(giver, Harness.Grant(person, Mute, inA)),
            By(giver, Harness.Grant(person, "alarms.view")),
            By(giver, Harness.Grant(person, "config.publish")),
            By(former, Harness.Grant(person, "alarms.comment")),
            By(_h.NewUser(admin: true), Harness.Grant(person, "config.licence")),
            By(UserId.New(), Harness.Grant(person, "alarms.close")),
            By(default, Harness.Grant(person, "alarms.acknowledge")),
            By(giver, Harness.Grant(person, "*")) with { Source = new GrantSource.DirectoryMapping(Guid.NewGuid(), "cn=all", _h.NewUser()) },
        ];
        await _h.Give(person, grants);

        var beyond = List(BeyondGiverKind.BeyondGiver);
        beyond.Page.Items.Select(e => (e.Grant.Id, e.Reason)).ShouldBe(
        [
            (grants[1].Id, "scope_wider"), (grants[2].Id, "constraints_weaker"), (grants[3].Id, "schedule_not_held"), (grants[4].Id, "permission_not_held"), (grants[5].Id, "rights_edit_required"),
        ], ignoreOrder: true);
        beyond.Totals.ShouldBe(new Dictionary<BeyondGiverKind, int> { [BeyondGiverKind.BeyondGiver] = 5, [BeyondGiverKind.GiverGone] = 1, [BeyondGiverKind.Service] = 2 }, ignoreOrder: true);
        List(BeyondGiverKind.GiverGone).Page.Items.ShouldHaveSingleItem().ShouldBe(new BeyondGiverEntry(grants[7], null));
        List(BeyondGiverKind.Service).Page.Items.Select(e => e.Grant.Id).ShouldBe([grants[8].Id, grants[9].Id], ignoreOrder: true);

        // The giver loses a right: what they gave with it is listed from then on, and nothing is taken away.
        await _h.Give(giver, Harness.Grant(giver, "config.rights.edit"));
        List(BeyondGiverKind.BeyondGiver).Page.Items.Single(e => e.Grant.Id == grants[0].Id).Reason.ShouldBe("permission_not_held");
        _h.Store.GetGrants(person).Count.ShouldBe(grants.Length);
    }

    [Fact]
    public async Task RGT_U_151_The_list_says_what_giving_would_refuse()
    {
        var random = new Random(151);
        T Any<T>(params T[] of) => of[random.Next(of.Length)];
        RightGrant Some(UserId user) => Harness.Grant(user, Any(Mute, "alarms.*", "alarms.view", "config.publish"),
            Any(GrantScope.All, new GrantScope(LocationsSubtree: [_h.BuildingA]), new GrantScope(LocationsSubtree: [_h.Floor1]), new GrantScope(Devices: [_h.DoorA1]), new GrantScope(TagsAny: [_h.TagFront])),
            Any(null, null, "office"), Any(GrantConstraints.None, new GrantConstraints(RequireReason: true), new GrantConstraints(RequireFourEyes: true, MaxDuration: TimeSpan.FromHours(1))));

        List<UserId> givers = [_h.NewUser(admin: true), _h.NewUser(admin: true, enabled: false), _h.NewUser(validUntil: Harness.Noon.AddDays(-1)), _h.NewUser()];
        for (var i = 0; i < 20; i++)
        {
            givers.Add(await GiverAsync([.. Enumerable.Range(0, random.Next(4)).Select(_ => Some(default))]));
        }

        var given = new List<RightGrant>();
        for (var i = 0; i < 40; i++)
        {
            // Some of those who give have rights from others, or (from before the rule) from themselves.
            var person = i < 5 ? givers[i + 4] : _h.NewUser();
            var some = Enumerable.Range(0, 10).Select(_ => By(Any([.. givers]), Some(person))).DistinctBy(Internal.Evaluation.GrantIdentity.Canonical).ToArray();
            await _h.Give(person, [.. _h.Store.GetGrants(person).Where(g => g.Permission == EscalationGuard.EditRights), .. some]);
            given.AddRange(_h.Store.GetGrants(person));
        }

        var listed = Pages(BeyondGiverKind.BeyondGiver).ToDictionary(e => e.Grant.Id, e => e.Reason);
        foreach (var grant in given)
        {
            var refused = _guard.CanChange(grant.CreatedBy, grant.User, [], [grant]);
            var expected = refused.IsSuccess ? null : refused.Error.Code.Value == "rights.self_change_forbidden" ? EscalationGuard.SelfChange : (string)refused.Error.Args["reason"]!;
            listed.GetValueOrDefault(grant.Id).ShouldBe(expected, grant.ToString());
        }

        listed.Values.Distinct().Count().ShouldBe(7, "every reason but an unknown giver");
        listed.Count.ShouldBeLessThan(given.Count);
    }

    [Fact]
    public async Task RGT_U_152_What_a_giver_has_is_read_once_for_all_their_grants()
    {
        var store = new CountingStore(_h.Store);
        var givers = new List<UserId>();
        for (var i = 0; i < 500; i++)
        {
            givers.Add(await GiverAsync(Harness.Grant(default, Mute, new GrantScope(LocationsSubtree: [_h.BuildingA]))));
        }

        var n = 0;
        for (var i = 0; i < 500; i++)
        {
            var person = _h.NewUser();
            await _h.Give(person, [.. Enumerable.Range(0, 10).Select(k => By(givers[n++ % givers.Count], Harness.Grant(person, Mute, k % 2 == 0 ? GrantScope.All : new GrantScope(Devices: [_h.DoorA1]))))]);
        }

        // The rights of the givers themselves are from an administrator.
        var list = new BeyondGiver(_h.Store, Guard(store));
        var result = list.List(BeyondGiverKind.BeyondGiver, null, new PageRequest(1000)).Value;

        result.Totals[BeyondGiverKind.BeyondGiver].ShouldBe(2_500);
        store.Reads.ShouldBe(500);
    }

    [Fact]
    public async Task RGT_U_153_Who_is_disabled_can_give_nothing_administrator_or_not()
    {
        var administrator = _h.NewUser(admin: true);
        var giver = await GiverAsync(Harness.Grant(default, Mute));
        var person = _h.NewUser();
        var script = _h.NewUser();
        RightGrant[] grants = [By(administrator, Harness.Grant(person, "config.publish")), By(giver, Harness.Grant(person, Mute))];
        await _h.Give(person, grants);
        await _h.Give(script, By(administrator, Harness.Grant(script, Mute)));
        var delegation = new RightsDelegation(_h.Store, _h.Users, _guard);
        List(BeyondGiverKind.BeyondGiver).Page.Items.ShouldBeEmpty();
        delegation.Check(administrator, script).ShouldBeNull();

        _h.Users.Disable(administrator);
        _h.Users.Disable(giver);

        var listed = List(BeyondGiverKind.BeyondGiver, person).Page.Items;
        listed.Select(e => e.Grant.Id).ShouldBe(grants.Select(g => g.Id), ignoreOrder: true);
        listed.ShouldAllBe(e => e.Reason == EscalationGuard.GiverDisabled);
        foreach (var actor in new[] { administrator, giver })
        {
            _guard.CanChange(actor, person, [], [Harness.Grant(person, Mute)]).Error.Args["reason"].ShouldBe(EscalationGuard.GiverDisabled);
            _guard.CanGrant(actor, Harness.Grant(person, Mute)).Error.Args["reason"].ShouldBe(EscalationGuard.GiverDisabled);
            _guard.RequireEditRights(actor).Error.Args["reason"].ShouldBe(EscalationGuard.GiverDisabled);
            delegation.Check(actor, script)!.Reason.ShouldBe(EscalationGuard.GiverDisabled);
        }
    }

    [Fact]
    public async Task RGT_U_154_The_pages_go_on_where_the_last_one_ended_and_the_totals_stay()
    {
        var giver = _h.NewUser();
        var people = new[] { _h.NewUser(), _h.NewUser(), _h.NewUser() };
        foreach (var person in people)
        {
            await _h.Give(person, [.. new[] { Mute, "alarms.view", "alarms.close", "alarms.comment" }.Select(p => By(giver, Harness.Grant(person, p)))]);
        }

        var first = _list.List(BeyondGiverKind.BeyondGiver, null, new PageRequest(5)).Value;
        first.Page.Items.Count.ShouldBe(5);
        first.Totals[BeyondGiverKind.BeyondGiver].ShouldBe(12);

        // A grant already shown goes away between two pages: nothing is skipped or shown twice.
        var gone = first.Page.Items[0].Grant;
        await _h.Give(gone.User, [.. _h.Store.GetGrants(gone.User).Where(g => g.Id != gone.Id)]);
        var second = _list.List(BeyondGiverKind.BeyondGiver, null, new PageRequest(100, first.Page.NextCursor)).Value;
        second.Page.Items.Count.ShouldBe(7);
        second.Page.NextCursor.ShouldBeNull();
        first.Page.Items.Concat(second.Page.Items).Select(e => e.Grant.Id).ShouldBeUnique();
        second.Totals[BeyondGiverKind.BeyondGiver].ShouldBe(11, "all of them, not only this page");

        // With a user the totals are that user's, whatever the kind asked for.
        var one = _list.List(BeyondGiverKind.Service, people[1], new PageRequest()).Value;
        one.Page.Items.ShouldBeEmpty();
        one.Totals[BeyondGiverKind.BeyondGiver].ShouldBe(people[1] == gone.User ? 3 : 4);
        _list.List(BeyondGiverKind.BeyondGiver, null, new PageRequest(5, "nonsense")).Error.Code.Value.ShouldBe("common.cursor.invalid");
    }

    private static RightGrant By(UserId giver, RightGrant grant) => grant with { CreatedBy = giver };

    private EscalationGuard Guard(IGrantStore store) => new(store, _h.Users, _h.Catalogue, _h.Evaluator, _h.Time, NullLogger<EscalationGuard>.Instance);

    private BeyondGiverResult List(BeyondGiverKind kind, UserId? user = null) => _list.List(kind, user, new PageRequest(1000)).Value;

    private IEnumerable<BeyondGiverEntry> Pages(BeyondGiverKind kind)
    {
        for (string? cursor = null; ;)
        {
            var page = _list.List(kind, null, new PageRequest(37, cursor)).Value.Page;
            foreach (var entry in page.Items)
            {
                yield return entry;
            }

            if ((cursor = page.NextCursor) is null)
            {
                yield break;
            }
        }
    }

    /// <summary>Somebody who may edit rights and has some more, all from an administrator.</summary>
    private async Task<UserId> GiverAsync(params RightGrant[] held)
    {
        var giver = _h.NewUser();
        var administrator = _h.NewUser(admin: true);
        await _h.Give(giver, [By(administrator, Harness.Grant(giver, "config.rights.edit")), .. held.Select(g => By(administrator, g with { User = giver }))]);
        return giver;
    }

    private sealed class CountingStore(IGrantStore inner) : IGrantStore
    {
        public event EventHandler<GrantsChangedEventArgs>? Changed
        {
            add => inner.Changed += value;
            remove => inner.Changed -= value;
        }

        public int Reads { get; private set; }

        public IReadOnlyList<RightGrant> GetGrants(UserId user)
        {
            Reads++;
            return inner.GetGrants(user);
        }

        public IReadOnlyCollection<UserId> GetUsers() => inner.GetUsers();

        public Task ReplaceAsync(UserId user, IReadOnlyList<RightGrant> grants, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> TryReplaceAsync(UserId user, IReadOnlyList<RightGrant> grants, IReadOnlyDictionary<UserId, IReadOnlyList<RightGrant>> basedOn, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
