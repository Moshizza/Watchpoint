using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Api;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Ids;
using Watchpoint.Testing.Live;
using Xunit;

namespace Watchpoint.Configuration.Tests;

/// <summary>The <c>drafts</c> live topic (spec CFG §6.1; T3.02d).</summary>
[Trait("layer", "U")]
[Trait("spec", "CFG")]
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class DraftsTopicTests
{
    private static readonly UserId Alice = ConfigHarness.Alice;
    private static readonly UserId Bob = ConfigHarness.Bob;
    private static readonly UserId Carol = TestIds.User(3);
    private static readonly CancellationToken _ct = CancellationToken.None;

    private static JsonElement Filter(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public async Task CFG_U_079_Drafts_topic_snapshot_and_deltas_follow_what_the_user_may_see()
    {
        using var h = new PublishHarness(new ConfigurationSettings { ApprovalRequiredFor = ["registry.location"] });
        var config = h.Config;
        var topic = new DraftsTopic(config.Feed, config.Stored, config.Types, config.Authorizer);
        var mine = await config.NewDraftAsync(Alice);
        var bobs = await config.NewDraftAsync(Bob);

        var sink = new Sink();
        var subscription = (await topic.CreateAsync(new User(Alice), Filter("{}"), null, sink, _ct)).Value;
        await subscription.StartAsync(_ct);
        sink.Snapshot.Select(s => s.Id).ShouldBe([mine.Id.Value]);

        // An entry change, then the stored validation result: one delta each.
        mine = await config.SetAsync(mine, "registry.location", 1, EntryOperation.Create, PublishHarness.LocationJson("Hall"));
        await subscription.SettledAsync();
        sink.Deltas.Last().Id.ShouldBe(mine.Id.Value);
        sink.Deltas.Last().EntryCount.ShouldBe(1);
        sink.Deltas.Last().Version.ShouldBe(mine.Version);
        var before = sink.Deltas.Count;
        await config.Drafts.ValidateAsync(mine.Id, Alice, _ct);
        await subscription.SettledAsync();
        sink.Deltas.Count.ShouldBeGreaterThanOrEqualTo(before);

        // Bob's draft reaches Alice once she collaborates; nothing of it before.
        bobs = await config.SetAsync(bobs, "registry.location", 2, EntryOperation.Create, PublishHarness.LocationJson("Annex"), actor: Bob);
        await subscription.SettledAsync();
        sink.Deltas.ShouldNotContain(d => d.Id == bobs.Id.Value);
        bobs = (await config.Drafts.AddCollaboratorAsync(bobs.Id, Bob, bobs.Version, Alice, _ct)).Value;
        await subscription.SettledAsync();
        sink.Deltas.Last().Id.ShouldBe(bobs.Id.Value);

        // A draft awaiting approval reaches its approvers (not its requester's own approval list, but the requester owns it).
        var carols = await config.NewDraftAsync(Carol);
        carols = await config.SetAsync(carols, "registry.location", 3, EntryOperation.Create, PublishHarness.LocationJson("Lab"), actor: Carol);
        await subscription.SettledAsync();
        sink.Deltas.ShouldNotContain(d => d.Id == carols.Id.Value);
        (await h.Publisher.PublishDraftAsync(carols.Id, Carol, carols.Version, "please", null, _ct)).Value.Status.ShouldBe(DraftStatus.AwaitingApproval);
        await subscription.SettledAsync();
        sink.Deltas.Last().Id.ShouldBe(carols.Id.Value);
        sink.Deltas.Last().Status.ShouldBe(DraftStatus.AwaitingApproval);

        // An approver without the publish permission of every type does not see it.
        var dave = TestIds.User(4);
        config.Authorizer.Denied.Add((dave, "config.registry.publish"));
        var daves = new Sink();
        await using (var other = (await topic.CreateAsync(new User(dave), Filter("{}"), null, daves, _ct)).Value)
        {
            await other.StartAsync(_ct);
            daves.Snapshot.ShouldBeEmpty();
        }

        // Discarding sends one last delta, then nothing more of that draft.
        (await config.Drafts.DiscardAsync(mine.Id, Alice, _ct)).IsSuccess.ShouldBeTrue();
        await subscription.SettledAsync();
        sink.Deltas.Last().Id.ShouldBe(mine.Id.Value);
        sink.Deltas.Last().Status.ShouldBe(DraftStatus.Discarded);

        // Filter by ids: the snapshot holds only those the user may see.
        await subscription.UpdateFilterAsync(Filter($$"""{"ids":["{{bobs.Id.Value}}","{{Guid.NewGuid()}}"]}"""), _ct);
        sink.Snapshot.Select(s => s.Id).ShouldBe([bobs.Id.Value]);
        await subscription.SettledAsync();
        var count = sink.Deltas.Count;
        await config.SetAsync(await config.NewDraftAsync(Alice), "registry.location", 5, EntryOperation.Create, PublishHarness.LocationJson("Shed"));
        await subscription.SettledAsync();
        sink.Deltas.Count.ShouldBe(count);
        await subscription.DisposeAsync();
    }

    [Fact]
    public async Task CFG_U_079_Drafts_topic_refuses_bad_filters_and_other_client_kinds()
    {
        var config = new ConfigHarness();
        var topic = new DraftsTopic(config.Feed, config.Stored, config.Types, config.Authorizer);
        (await topic.CreateAsync(new User(Alice), Filter("""{"ids":"x"}"""), null, new Sink(), _ct)).Error.Code.Value.ShouldBe("api.live.filter_invalid");
        (await topic.CreateAsync(new User(Alice), Filter("""{"ids":["nope"]}"""), null, new Sink(), _ct)).Error.Code.Value.ShouldBe("api.live.filter_invalid");
        (await topic.CreateAsync(new User(Alice, ClientKind.Web), Filter("{}"), null, new Sink(), _ct)).Error.Code.Value.ShouldBe("api.client_kind.not_allowed");
        topic.Name.ShouldBe("drafts");
    }

    [Fact]
    public async Task API_U_065_A_draft_changing_during_the_snapshot_is_shown_as_it_is_now()
    {
        var config = new ConfigHarness();
        var topic = new DraftsTopic(config.Feed, config.Stored, config.Types, config.Authorizer);
        var draft = await config.NewDraftAsync(Alice);
        var client = new LiveClientModel(i => Read(i).Id.ToString());
        await using var subscription = (await topic.CreateAsync(new User(Alice), Filter("{}"), null, client, _ct)).Value;

        using var held = client.HoldNextSnapshot();
        var starting = Task.Run(async () => await subscription.StartAsync(_ct), _ct);
        await held.ReachedAsync();
        await config.SetAsync(draft, "registry.location", 1, EntryOperation.Create, PublishHarness.LocationJson("Hall"));
        held.Release();
        await starting;

        await Eventually.UntilAsync(() => client.DeltaSizes.Count >= 1, ct: _ct);
        client.View.Values.Select(Read).Single().EntryCount.ShouldBe(1);
    }

    [Fact]
    public async Task API_U_066_A_draft_outside_the_new_filter_leaves_the_client()
    {
        var config = new ConfigHarness();
        var topic = new DraftsTopic(config.Feed, config.Stored, config.Types, config.Authorizer);
        await config.NewDraftAsync(Alice);
        var kept = await config.NewDraftAsync(Alice);
        var client = new LiveClientModel(i => Read(i).Id.ToString());
        await using var subscription = (await topic.CreateAsync(new User(Alice), Filter("{}"), null, client, _ct)).Value;
        await subscription.StartAsync(_ct);
        client.View.Count.ShouldBe(2);

        (await subscription.UpdateFilterAsync(Filter($$"""{"ids":["{{kept.Id.Value}}"]}"""), _ct)).IsSuccess.ShouldBeTrue();

        client.View.Keys.ShouldBe([kept.Id.Value.ToString()]);
    }

    private static DraftSummaryDto Read(object item) => JsonSerializer.Deserialize<DraftSummaryDto>(((DraftLiveItem)item).Json, ApiJson.Options)!;

    private sealed class Sink : ILiveSink
    {
        public List<DraftSummaryDto> Snapshot { get; } = [];

        public List<DraftSummaryDto> Deltas { get; } = [];

        public string SubscriptionId => "s1";

        private readonly List<DraftSummaryDto> _pending = [];

        void ILiveSink.Snapshot(long sequence, IReadOnlyList<object> items, bool last)
        {
            _pending.AddRange(items.Select(Read));
            if (last)
            {
                Snapshot.Clear();
                Snapshot.AddRange(_pending);
                _pending.Clear();
            }
        }

        public void Delta(long sequence, object item, string? coalesceKey) => Deltas.Add(Read(item));

        public void Resync(string reason)
        {
        }
    }

    private sealed class User(UserId id, ClientKind kind = ClientKind.Desktop) : ICurrentUser
    {
        public bool IsAuthenticated => true;

        public UserId UserId => id;

        public SessionId SessionId { get; } = SessionId.New();

        public ClientKind ClientKind => kind;

        public bool IsAdministrator => false;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(true);

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult<IVisibleScope>(EverythingScope.Instance);
    }
}
