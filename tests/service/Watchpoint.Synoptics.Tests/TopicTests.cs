using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Storage.Contracts;
using Watchpoint.Synoptics.Contracts;
using Watchpoint.Synoptics.Internal.Live;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Live;
using Xunit;
using static Watchpoint.Synoptics.Tests.Harness;

namespace Watchpoint.Synoptics.Tests;

/// <summary>The <c>synoptics</c> topic (spec SYN §7.4).</summary>
[Trait("layer", "U")]
[Trait("spec", "SYN")]
public sealed class TopicTests : IDisposable
{
    private readonly FakeTimeProvider _time = new();
    private readonly Harness _h;

    public TopicTests() => _h = new Harness(configure: services => services.AddSingleton<TimeProvider>(_time));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Mine => $$"""{"ids":["{{PlanId}}"]}""";

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task SYN_U_131_The_snapshot_holds_the_plans_the_subscriber_may_open_and_no_other()
    {
        await _h.ApplyAsync(3, Entry(Plan(_h.DoorElement())));
        var list = new LiveClientModel(Key, Removed);
        var named = new LiveClientModel(Key, Removed);
        await using var all = await SubscribeAsync(Alice, "{}", list);
        await using var one = await SubscribeAsync(Alice, Mine, named);

        var item = list.View.Values.Cast<SynopticLiveItem>().ShouldHaveSingleItem();
        item.ShouldBe(new SynopticLiveItem(PlanId, 3, null, false));
        named.Shown<SynopticLiveItem>(PlanId.ToString())!.View.ShouldNotBeNullOrEmpty();

        var sight = _h.Sights.For(Bob);
        sight.Devices = [_h.DoorB];
        sight.Covered = [];
        var other = new LiveClientModel(Key, Removed);
        var otherNamed = new LiveClientModel(Key, Removed);
        await using var theirs = await SubscribeAsync(Bob, "{}", other);
        await using var theirsNamed = await SubscribeAsync(Bob, Mine, otherNamed);
        other.View.ShouldBeEmpty();
        otherNamed.View.ShouldBeEmpty();
    }

    [Fact]
    public async Task SYN_U_132_A_publish_and_a_deletion_reach_the_subscriber()
    {
        await _h.ApplyAsync(1, Entry(Plan(_h.DoorElement())));
        var client = new LiveClientModel(Key, Removed);
        await using var subscription = await SubscribeAsync(Alice, Mine, client);
        var first = client.Shown<SynopticLiveItem>(PlanId.ToString())!;

        await _h.ApplyAsync(2, Entry(Plan(_h.DoorElement(x: 500)), EntryOperation.Update));
        await Eventually.UntilAsync(() => client.Shown<SynopticLiveItem>(PlanId.ToString()) is { Version: 2 } now && now.View != first.View, ct: Ct);

        await _h.ApplyAsync(3, Entry(null, EntryOperation.Delete));
        await Eventually.UntilAsync(() => client.View.Count == 0, ct: Ct);
    }

    [Fact]
    public async Task SYN_U_133_A_change_of_another_node_is_told_by_the_part_of_the_configuration()
    {
        await _h.ApplyAsync(1, Entry(Plan(_h.DoorElement())));
        var client = new LiveClientModel(Key, Removed);
        await using var subscription = await SubscribeAsync(Alice, "{}", client);

        // Written by another node: nothing here applied it.
        var key = ("synoptics.document", PlanId);
        _h.Store.Documents[key] = _h.Store.Documents[key] with { Version = 7 };
        await _h.Get<IEnumerable<IConfigurationPart>>().Single(p => p.Part == ConfigurationParts.Synoptics).ReloadAsync(Ct);

        await Eventually.UntilAsync(() => client.Shown<SynopticLiveItem>(PlanId.ToString()) is { Version: 7 }, ct: Ct);
    }

    [Fact]
    public async Task SYN_U_134_A_change_of_the_registry_is_told_once_for_a_burst_when_it_changes_what_is_read()
    {
        await _h.ApplyAsync(1, Entry(Plan(_h.DoorElement(), _h.DoorElement(2, _h.DoorB, 500))));
        var client = new LiveClientModel(Key, Removed);
        await using var subscription = await SubscribeAsync(Alice, Mine, client);
        var first = client.Shown<SynopticLiveItem>(PlanId.ToString())!;

        // The door goes: the same version of the plan now reads differently.
        _h.Registry.Remove(_h.DoorB);
        _h.Registry.RaiseChanged();
        _h.Registry.RaiseChanged();
        _time.Advance(PlanChanges.RegistryDelay);

        await Eventually.UntilAsync(() => client.Shown<SynopticLiveItem>(PlanId.ToString())!.View != first.View, ct: Ct);
        client.DeltaSizes.ShouldBe([1]);
    }

    [Fact]
    public async Task SYN_U_135_After_a_change_of_rights_the_client_drops_what_it_held_and_gets_what_is_left()
    {
        await _h.ApplyAsync(1, Entry(Plan(_h.DoorElement())));
        var client = new LiveClientModel(Key, Removed);
        await using var subscription = await SubscribeAsync(Alice, Mine, client);
        client.View.Count.ShouldBe(1);

        var sight = _h.Sights.For(Alice);
        sight.Devices = [];
        sight.Covered = [];
        await subscription.ResyncAsync("rightsChanged", Ct);

        client.View.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{"ids":"all"}""")]
    [InlineData("""{"ids":["plan"]}""")]
    [InlineData("""{"ids":[1]}""")]
    [InlineData("""[]""")]
    public async Task SYN_U_136_A_filter_that_is_not_understood_is_refused(string filter)
    {
        var created = await Topic.CreateAsync(new User(Alice), JsonDocument.Parse(filter).RootElement, null, new LiveClientModel(Key), Ct);

        created.Error.Code.Value.ShouldBe("api.live.filter_invalid");
    }

    [Fact]
    public async Task SYN_U_137_One_subscription_names_at_most_20_plans()
    {
        var ids = string.Join(',', Enumerable.Range(0, SynopticsTopic.MaxIds + 1).Select(_ => $"\"{Guid.NewGuid()}\""));

        var created = await Topic.CreateAsync(new User(Alice), JsonDocument.Parse($$"""{"ids":[{{ids}}]}""").RootElement, null, new LiveClientModel(Key), Ct);

        created.Error.Code.Value.ShouldBe("api.live.filter_invalid");
        Topic.FiltersByRights.ShouldBeTrue();
        Topic.OperationRead.ShouldBeTrue();
        Topic.Permission!.Value.Value.ShouldBe("operate.devices.view");
    }

    [Fact]
    public async Task SYN_U_142_A_read_that_fails_closes_nothing_and_is_made_again()
    {
        await _h.ApplyAsync(1, Entry(Plan(_h.DoorElement())));
        var client = new LiveClientModel(Key, Removed);
        await using var subscription = await SubscribeAsync(Alice, Mine, client);

        _h.Store.Down = true;
        var loads = _h.Store.Loads;
        _h.Get<PlanChanges>().Published();
        await Eventually.UntilAsync(() => _h.Store.Loads >= loads + 2, ct: Ct);
        client.View.Count.ShouldBe(1);
        client.DeltaSizes.ShouldBeEmpty();

        _h.Store.Down = false;
        await Eventually.UntilAsync(
            () =>
            {
                _time.Advance(TimeSpan.FromSeconds(60));
                return client.Snapshots == 2;
            },
            ct: Ct);
        client.View.Count.ShouldBe(1);
    }

    [Fact]
    public async Task SYN_U_143_After_a_change_of_rights_nothing_stays_while_the_plan_cannot_be_read()
    {
        await _h.ApplyAsync(1, Entry(Plan(_h.DoorElement())));
        var client = new LiveClientModel(Key, Removed);
        await using var subscription = await SubscribeAsync(Alice, Mine, client);

        _h.Store.Down = true;
        await Should.ThrowAsync<TimeoutException>(async () => await subscription.ResyncAsync("rightsChanged", Ct));

        client.View.ShouldBeEmpty();
    }

    [Fact]
    public async Task SYN_U_144_Changes_that_wait_are_read_for_once()
    {
        await _h.ApplyAsync(1, Entry(Plan(_h.DoorElement())));
        var client = new LiveClientModel(Key, Removed);
        await using var subscription = await SubscribeAsync(Alice, Mine, client);
        var loads = _h.Store.Loads;
        var gate = new TaskCompletionSource();
        _h.Store.Gate = gate.Task;

        var changes = _h.Get<PlanChanges>();
        changes.Published();
        await Eventually.UntilAsync(() => _h.Store.Loads == loads + 1, ct: Ct);
        for (var i = 0; i < 5; i++)
        {
            changes.Published();
        }

        var key = ("synoptics.document", PlanId);
        _h.Store.Documents[key] = _h.Store.Documents[key] with { Version = 9 };
        gate.SetResult();

        await Eventually.UntilAsync(() => ((LiveSubscription)subscription).IsUpToDate, ct: Ct);
        _h.Store.Loads.ShouldBe(loads + 2);
    }

    [Fact]
    public void SYN_U_145_While_the_registry_goes_on_changing_it_is_told_ever_more_rarely()
    {
        var changes = _h.Get<PlanChanges>();
        var told = 0;
        changes.Changed += () => told++;

        // Five minutes of an import, a change every 100 ms.
        for (var i = 0; i < 3000; i++)
        {
            _h.Registry.RaiseChanged();
            _time.Advance(TimeSpan.FromMilliseconds(100));
        }

        told.ShouldBeInRange(10, 16);

        // Quiet again: the next change is told as fast as the first.
        _time.Advance(PlanChanges.LongestDelay);
        _time.Advance(PlanChanges.Quiet);
        told = 0;
        _h.Registry.RaiseChanged();
        _time.Advance(PlanChanges.RegistryDelay);
        told.ShouldBe(1);
    }

    private ILiveTopic Topic => _h.Get<IEnumerable<ILiveTopic>>().Single(t => t.Name == "synoptics");

    private static string Key(object item) => ((SynopticLiveItem)item).Id.ToString();

    private static bool Removed(object item) => ((SynopticLiveItem)item).Removed;

    private async Task<ILiveSubscription> SubscribeAsync(UserId user, string filter, LiveClientModel client)
    {
        var subscription = (await Topic.CreateAsync(new User(user), JsonDocument.Parse(filter).RootElement, null, client, Ct)).ShouldBeSuccess();
        await subscription.StartAsync(Ct);
        return subscription;
    }

    private sealed class User(UserId id) : ICurrentUser
    {
        public bool IsAuthenticated => true;

        public UserId UserId => id;

        public SessionId SessionId => default;

        public ClientKind ClientKind => ClientKind.Web;

        public bool IsAdministrator => false;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(true);

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) => throw new NotSupportedException();
    }
}
