using System.Text.Json;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Live;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Live;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>The <c>alarms</c> topic loses no update (spec API §8.4, ALM §8; T1.25e).</summary>
[Trait("layer", "U")]
[Trait("spec", "API")]
[Collection(BusyThreads.Name)]
public sealed class LiveOrderTests : AlarmRig
{
    private readonly AlarmsTopic _topic;

    public LiveOrderTests() => _topic = new AlarmsTopic(_runtime, _query, _bands, new DiscardingNoticeSender());

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LiveClientModel Client() => new(i => ((AlarmDto)i).Id.ToString(), i => ((AlarmDto)i).Removed);

    [Fact]
    public async Task API_U_100_A_list_of_alarms_is_dropped_on_a_change_of_rights_before_the_new_rights_are_read()
    {
        Raise(Load(), Ids.D1);
        var client = Client();
        var user = new User();
        await using var subscription = (await _topic.CreateAsync(user, JsonDocument.Parse("{}").RootElement, null, client, Ct)).Value;
        await subscription.StartAsync(Ct);
        client.View.ShouldNotBeEmpty();

        user.RightsUnread = true;
        await Should.ThrowAsync<TimeoutException>(async () => await subscription.ResyncAsync("rightsChanged", Ct));

        client.View.ShouldBeEmpty();
    }

    [Fact]
    public async Task API_U_069_Alarms_raised_together_all_reach_the_client()
    {
        const int Workers = 8;
        const int PerWorker = 1_000;
        var template = Raise(Load(), Ids.D1);
        var clients = Enumerable.Range(0, 4).Select(_ => Client()).ToList();
        var subscriptions = new List<ILiveSubscription>();
        foreach (var client in clients)
        {
            subscriptions.Add(await StartAsync(client));
        }

        using var start = new Barrier(Workers);
        await Task.WhenAll(Enumerable.Range(0, Workers).Select(partition => Task.Factory.StartNew(
            () =>
            {
                var emitter = new FakeEmitter(partition, _t0, []);
                start.SignalAndWait();
                for (var i = 0; i < PerWorker; i++)
                {
                    var alarm = template with { Id = AlarmId.New(), Partition = partition };
                    _runtime.Publish(emitter, [new AlarmTransition("alarm.raised", alarm, AlarmActor.System, _t0)]);
                }
            }, Ct, TaskCreationOptions.LongRunning, TaskScheduler.Default)));

        foreach (var client in clients)
        {
            await Eventually.UntilAsync(() => client.DeltaSizes.Count == Workers * PerWorker, ct: Ct);
            client.Overtaken.ShouldBe(0);
            client.View.Count.ShouldBe((Workers * PerWorker) + 1);
        }

        foreach (var subscription in subscriptions)
        {
            await subscription.DisposeAsync();
        }
    }

    [Fact]
    public async Task API_U_065_An_alarm_changing_during_the_snapshot_is_shown_as_it_is_now()
    {
        var alarm = Raise(Load(), Ids.D1);
        var client = Client();

        using var held = client.HoldNextSnapshot();
        var starting = Task.Run(() => StartAsync(client), Ct);
        await held.ReachedAsync();
        await _service.AcknowledgeAsync(alarm.Id, _op, Ct);
        held.Release();
        await using var subscription = await starting;

        await Eventually.UntilAsync(() => client.DeltaSizes.Count == 1, ct: Ct);
        client.Shown<AlarmDto>(alarm.Id.Value.ToString())!.State.ShouldBe("acknowledged");
    }

    [Fact]
    public async Task API_U_066_Alarms_outside_the_new_filter_leave_the_client_in_one_delta()
    {
        var rule = Load();
        var client = Client();
        await using var subscription = await StartAsync(client);
        Raise(rule, Ids.D1);
        Raise(rule, Ids.D2);
        await Eventually.UntilAsync(() => client.View.Count == 2, ct: Ct);

        (await subscription.UpdateFilterAsync(JsonDocument.Parse("""{"states":["acknowledged"]}""").RootElement, Ct)).IsSuccess.ShouldBeTrue();

        await Eventually.UntilAsync(() => client.DeltaSizes.Sum() == 4, ct: Ct);
        client.View.ShouldBeEmpty();
        client.DeltaSizes.ShouldBe([1, 1, 2]);
    }

    [Fact]
    public async Task API_U_066_A_wider_filter_keeps_the_alarms_already_shown()
    {
        var rule = Load();
        var first = Raise(rule, Ids.D1);
        Raise(rule, Ids.D2);
        await _service.AcknowledgeAsync(first.Id, _op, Ct);
        var client = Client();
        await using var subscription = await StartAsync(client);
        async Task Filter(string filter)
        {
            (await subscription.UpdateFilterAsync(JsonDocument.Parse(filter).RootElement, Ct)).IsSuccess.ShouldBeTrue();
            await subscription.SettledAsync();
        }

        await Filter("""{"states":["acknowledged"]}""");
        client.View.Keys.ShouldBe([first.Id.Value.ToString()]);
        await Filter("{}");

        client.View.Count.ShouldBe(2);
    }

    private async Task<ILiveSubscription> StartAsync(LiveClientModel client)
    {
        var subscription = (await _topic.CreateAsync(new User(), JsonDocument.Parse("{}").RootElement, null, client, Ct)).Value;
        await subscription.StartAsync(Ct);
        return subscription;
    }

    internal sealed class User : ICurrentUser
    {
        public bool IsAuthenticated => true;

        public UserId UserId { get; } = UserId.New();

        public SessionId SessionId { get; } = SessionId.New();

        public ClientKind ClientKind => ClientKind.Web;

        public bool IsAdministrator => true;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(true);

        public bool RightsUnread { get; set; }

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) =>
            RightsUnread ? throw new TimeoutException("rights") : ValueTask.FromResult<IVisibleScope>(EverythingScope.Instance);
    }
}
