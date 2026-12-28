using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Api.Internal.Live.Topics;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Xunit;

namespace Watchpoint.Api.Tests.Live;

/// <summary>The <c>popups</c> topic (spec API §8.5): what comes up on the screen of a person.</summary>
public sealed class PopupsTopicTests : IDisposable
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly Source _alarms = new("alarm");
    private readonly Source _automations = new("automation");
    private readonly PopupsTopic _topic;

    public PopupsTopicTests() => _topic = new PopupsTopic([_alarms, _automations], time: _time);

    public void Dispose() => _topic.Dispose();

    private async Task<(LiveSubscription Subscription, Screen Screen)> SignIn(Person person)
    {
        var screen = new Screen();
        var subscription = (LiveSubscription)(await _topic.CreateAsync(person, JsonDocument.Parse("{}").RootElement, null, screen, TestContext.Current.CancellationToken)).Value;
        await subscription.StartAsync(TestContext.Current.CancellationToken);
        return (subscription, screen);
    }

    private static Task Settled(LiveSubscription subscription) => Eventually(() => subscription.IsUpToDate);

    private static Task Eventually(Func<bool> condition) => Watchpoint.Testing.Async.Eventually.UntilAsync(condition, ct: TestContext.Current.CancellationToken);

    [Fact]
    public async Task API_U_113_What_is_open_comes_first_then_what_opens_opens_again_and_goes()
    {
        var (person, other) = (new Person(), new Person());
        var (known, next, panel) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        _alarms.Open(new LivePopup(known, "raised", Restored: true), person);
        var (subscription, screen) = await SignIn(person);
        var (elsewhere, others) = await SignIn(other);
        screen.Snapshots.ShouldBe([new PopupLiveItem("alarm", known, "raised", Restored: true)]);
        others.Snapshots.ShouldBeEmpty();

        _time.Advance(PopupsTopic.Pace);
        _alarms.Open(new LivePopup(next, "raised"), person);
        await Settled(subscription);
        screen.Deltas.ShouldHaveSingleItem().ShouldBe([new PopupLiveItem("alarm", next, "raised")]);

        // Another occasion opens it again; the same id of another kind is another popup.
        _time.Advance(PopupsTopic.Pace);
        _alarms.Open(new LivePopup(next, "escalated1"), person);
        await Settled(subscription);
        _time.Advance(PopupsTopic.Pace);
        _automations.Open(new LivePopup(next, "r1"), person);
        await Settled(subscription);
        screen.Deltas.Skip(1).SelectMany(d => d).ShouldBe([new PopupLiveItem("alarm", next, "escalated1"), new PopupLiveItem("automation", next, "r1")]);

        // Any may have changed: what went is told, what stayed is not. A second person never heard of any of it.
        _time.Advance(PopupsTopic.Pace);
        _alarms.Forget();
        await Settled(subscription);
        screen.Deltas[^1].ShouldBe([new PopupLiveItem("alarm", known, "raised", Removed: true, Restored: true), new PopupLiveItem("alarm", next, "escalated1", Removed: true)], ignoreOrder: true);
        _time.Advance(PopupsTopic.Pace);
        _automations.Open(new LivePopup(panel, "r2"), person);
        await Settled(elsewhere);
        others.Deltas.ShouldBeEmpty();
        await subscription.DisposeAsync();
        await elsewhere.DisposeAsync();
    }

    [Fact]
    public async Task API_U_114_A_storm_is_told_at_most_once_a_second()
    {
        var person = new Person();
        var (subscription, screen) = await SignIn(person);

        for (var i = 0; i < 400; i++)
        {
            _alarms.Open(new LivePopup(Guid.NewGuid(), "raised"), person);
        }

        await Settled(subscription);
        screen.Deltas.Select(d => d.Count).ShouldBe([1], "the first at once");
        _time.Advance(PopupsTopic.Pace);
        await Settled(subscription);
        screen.Deltas.Select(d => d.Count).ShouldBe([1, 399]);

        // One that opened and went within the second is not told at all.
        var brief = Guid.NewGuid();
        _alarms.Open(new LivePopup(brief, "raised"), person);
        _alarms.Close(brief);
        _time.Advance(PopupsTopic.Pace);
        await Settled(subscription);
        screen.Deltas.Count.ShouldBe(2);
        await subscription.DisposeAsync();
    }

    [Fact]
    public async Task API_U_115_A_person_whose_rights_cannot_be_read_does_not_keep_the_popup_from_the_others()
    {
        var (person, broken) = (new Person(), new Person());
        var (first, _) = await SignIn(broken);
        var (second, screen) = await SignIn(person);
        _alarms.FailsFor = broken.UserId;

        _alarms.Open(new LivePopup(Guid.NewGuid(), "raised"), person, broken);

        await Eventually(() => screen.Deltas.Count == 1);
        _alarms.FailsFor = null;
        await first.DisposeAsync();
        await second.DisposeAsync();
    }

    private sealed class Source(string kind) : ILivePopupSource
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<Guid, (LivePopup Popup, UserId[] For)> _open = [];

        public string Kind => kind;

        public UserId? FailsFor { get; set; }

        public event Action<Guid?>? Changed;

        public void Open(LivePopup popup, params Person[] people)
        {
            lock (_gate)
            {
                _open[popup.Id] = (popup, [.. people.Select(p => p.UserId)]);
            }

            Changed?.Invoke(popup.Id);
        }

        public void Close(Guid id)
        {
            lock (_gate)
            {
                _open.Remove(id);
            }

            Changed?.Invoke(id);
        }

        public void Forget()
        {
            lock (_gate)
            {
                _open.Clear();
            }

            Changed?.Invoke(null);
        }

        public IReadOnlyList<LivePopup> OpenFor(ICurrentUser user, Guid? id = null)
        {
            if (user.UserId == FailsFor)
            {
                throw new TimeoutException();
            }

            lock (_gate)
            {
                return [.. _open.Values.Where(o => (id ?? o.Popup.Id) == o.Popup.Id && o.For.Contains(user.UserId)).Select(o => o.Popup)];
            }
        }
    }

    private sealed class Screen : ILiveSink
    {
        public List<PopupLiveItem> Snapshots { get; } = [];

        public List<IReadOnlyList<PopupLiveItem>> Deltas { get; } = [];

        public string SubscriptionId => "s";

        public void Snapshot(long sequence, IReadOnlyList<object> items, bool last) => Snapshots.AddRange(items.Cast<PopupLiveItem>());

        public void Delta(long sequence, object item, string? coalesceKey) => Deltas.Add([.. ((ILiveDeltaBatch)item).Items.Cast<PopupLiveItem>()]);

        public void Resync(string reason)
        {
        }
    }

    private sealed class Person : ICurrentUser
    {
        public bool IsAuthenticated => true;

        public UserId UserId { get; } = UserId.New();

        public SessionId SessionId { get; } = SessionId.New();

        public ClientKind ClientKind => ClientKind.Desktop;

        public bool IsAdministrator => false;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(true);

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) => throw new NotSupportedException();
    }
}
