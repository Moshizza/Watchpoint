using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Control;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Testing.Live;
using Xunit;

namespace Watchpoint.Automations.Tests;

/// <summary>What open screens follow: runs and questions (spec AUT §10).</summary>
public sealed class LiveTests : IDisposable
{
    private static readonly Guid _guards = Guid.NewGuid();
    private readonly EngineSite _s = new();

    public void Dispose() => _s.Dispose();

    private Task<AutomationId> PublishAskingAsync() => _s.PublishAsync(d => (d["nodes"], d["edges"]) = (JsonNode.Parse($$"""
        [{"id":"ask","type":"askOperator","audience":{"groups":["{{_guards}}"]},"kind":"confirm","text":{"default":"Open?"},"timeout":"PT5M"},{"id":"end","type":"end"}]
        """), JsonNode.Parse("""[{"from":"ask","to":"end"}]""")));

    private Caller Person(string name) => new(_s.Harness.Users.Add(name, UserKind.Person), SessionId.New(), ClientKind.Web);

    private static async Task<ILiveSubscription> FollowAsync(ILiveTopic topic, Caller who, LiveClientModel client)
    {
        var subscription = (await topic.CreateAsync(new Subscriber(who), JsonDocument.Parse("{}").RootElement, null, client, Harness.Ct)).Value;
        await subscription.StartAsync(Harness.Ct);
        return subscription;
    }

    private static string Of(LiveClientModel client) => string.Join(' ', client.View.Values.Cast<AutomationRunLiveItem>().Select(i => $"{i.Status}:{string.Join(',', i.At)}"));

    private static string Questions(LiveClientModel client) => string.Join(' ', client.View.Values.Cast<AutomationTaskLiveItem>().Select(i => i.Open ? "open" : "over"));

    [Fact]
    public async Task AUT_U_199_The_runs_reach_who_may_see_the_automation_until_they_end()
    {
        var (alice, bob) = (Person("Alice"), Person("Bob"));
        var id = await PublishAskingAsync();
        await using var node = await EngineNode.CreateAsync(_s);
        var topic = node.RunsTopic();
        var (early, late, others) = (new LiveClientModel(Key), new LiveClientModel(Key), new LiveClientModel(Key));
        // Bob has the right in another building.
        _s.Harness.Rights.Places[(bob.User, AutomationPermissions.View)] = [_s.Harness.BuildingB];
        await using var first = await FollowAsync(topic, alice, early);
        await using var none = await FollowAsync(topic, bob, others);
        early.View.ShouldBeEmpty();

        node.TakeLease();
        var run = _s.Request(id);
        await _s.UntilAsync(() => Of(early) == "running:ask", "it is at the question");
        await using var second = await FollowAsync(topic, alice, late);
        Of(late).ShouldBe("running:ask");
        ((AutomationRunLiveItem)late.View.Values.Single()).AutomationId.ShouldBe(id.Value);

        (await node.Control.HoldAsync(run, alice, Harness.Ct)).IsSuccess.ShouldBeTrue();
        await _s.UntilAsync(() => Of(early) == "held:ask", "it is held");
        (await node.Control.CancelAsync(run, alice, Harness.Ct)).IsSuccess.ShouldBeTrue();
        await _s.UntilAsync(() => Of(early) == "ended:" && Of(late) == "ended:", "it ended");
        others.View.ShouldBeEmpty();
        others.DeltaSizes.ShouldBeEmpty();

        // What is over is not in a new snapshot.
        var after = new LiveClientModel(Key);
        await using var third = await FollowAsync(topic, alice, after);
        after.View.ShouldBeEmpty();

        static string Key(object item) => ((AutomationRunLiveItem)item).Id.ToString();
    }

    [Fact]
    public async Task AUT_U_200_A_question_reaches_who_is_asked_and_goes_when_somebody_answered()
    {
        var (alice, bob) = (Person("Alice"), Person("Bob"));
        _s.Groups.Members[_guards] = [alice.User];
        var id = await PublishAskingAsync();
        await using var node = await EngineNode.CreateAsync(_s);
        var topic = node.TasksTopic();
        var (early, late, others) = (new LiveClientModel(Key), new LiveClientModel(Key), new LiveClientModel(Key));
        await using var first = await FollowAsync(topic, alice, early);
        await using var none = await FollowAsync(topic, bob, others);

        node.TakeLease();
        var run = _s.Request(id);
        await _s.UntilAsync(() => Questions(early) == "open", "it asks");
        await using var second = await FollowAsync(topic, alice, late);
        Questions(late).ShouldBe("open");
        var asked = (AutomationTaskLiveItem)late.View.Values.Single();
        asked.Run.ShouldBe(run.Value);

        (await node.Questions.AnswerAsync(run, asked.Number, "yes", alice, Harness.Ct)).IsSuccess.ShouldBeTrue();
        await _s.UntilAsync(() => Questions(early) == "over" && Questions(late) == "over", "it is answered");
        await _s.UntilAsync(() => _s.Ended().Count == 1, "the run ends");
        await first.SettledAsync();

        // Once each: that it asks, and that it does not any more.
        early.DeltaSizes.ShouldBe([1, 1]);
        others.DeltaSizes.ShouldBeEmpty();

        static string Key(object item) => $"{((AutomationTaskLiveItem)item).Run}/{((AutomationTaskLiveItem)item).Number}";
    }

    private sealed class Subscriber(Caller who) : ICurrentUser
    {
        public bool IsAuthenticated => true;

        public UserId UserId => who.User;

        public SessionId SessionId => who.Session;

        public ClientKind ClientKind => who.Client;

        public string? WorkstationId => who.Workstation;

        public bool IsAdministrator => false;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(true);

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) => throw new NotSupportedException();
    }
}
