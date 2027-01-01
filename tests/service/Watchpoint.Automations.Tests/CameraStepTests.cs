using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Control;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Xunit;

namespace Watchpoint.Automations.Tests;

/// <summary>Pictures, bookmarks and cameras on screens (spec AUT §7.9).</summary>
public sealed class CameraStepTests : IAsyncDisposable
{
    private const string Linked = "\"camerasOf\":\"{{trigger.device}}\"";
    private static readonly UserId _guard = UserId.New();
    private readonly EngineSite _s = new();
    private readonly DeviceId _hall;
    private readonly DeviceId _yard;
    private AutomationId _automation;
    private EngineNode? _node;

    public CameraStepTests()
    {
        _hall = H.Registry.Add("video.camera", H.BuildingA);
        _yard = H.Registry.Add("video.camera", H.BuildingB);
        H.Registry.Cameras[H.DoorA1] = [_hall, _yard];
    }

    private Harness H => _s.Harness;

    public async ValueTask DisposeAsync()
    {
        if (_node is not null)
        {
            await _node.DisposeAsync();
        }

        _s.Dispose();
    }

    private static string Snapshot(string cameras = Linked, string more = "") => $$"""{"id":"shot","type":"snapshot",{{cameras}}{{more}}}""";

    private static string Bookmark(string cameras = Linked, string more = "") => $$"""{"id":"mark","type":"bookmark",{{cameras}},"text":"Forced"{{more}}}""";

    private static string Show(string cameras = Linked, string more = ",\"text\":\"Look\"") =>
        $$$"""{"id":"show","type":"showOnScreens",{{{cameras}}},"to":{"users":["{{{_guard}}}"]}{{{more}}}}""";

    private static string Named(params DeviceId[] cameras) => $"\"cameras\":[{string.Join(',', cameras.Select(c => $"\"{c.Value}\""))}]";

    private static void Flow(JsonObject d, string nodes, string edges = "") => (d["nodes"], d["edges"]) = (JsonNode.Parse($"[{nodes}]"), JsonNode.Parse($"[{edges}]"));

    private Task<AutomationId> PublishAsync(string nodes, string edges = "", string key = "films") => _s.PublishAsync(d => Flow(d, nodes, edges), key);

    private async Task<string> EndAsync(int count = 1)
    {
        await _s.UntilAsync(() => _s.Ended().Count >= count, "it runs to its end");
        return _s.Ended()[^1];
    }

    [Fact]
    public void AUT_U_208_Steps_with_cameras_are_read_and_what_is_wrong_is_named()
    {
        IEnumerable<string> Problems(string nodes, string edges = "") => H.Compile(H.Document(d => Flow(d, nodes, edges))).Problems.Lines();

        Problems($"{Snapshot()},{Bookmark(Named(_hall))},{Show(more: ""","duration":"PT1M" """)}", """{"from":"shot","to":"mark"},{"from":"mark","to":"show"}""").ShouldBeEmpty();
        Problems("""{"id":"a","type":"snapshot"}""").ShouldBe(["common.value.required /nodes/0/cameras"]);
        Problems(Snapshot("\"cameras\":[]")).ShouldBe(["common.value.out_of_range /nodes/0/cameras"]);
        Problems(Snapshot(Named([.. Enumerable.Range(0, 5).Select(_ => DeviceId.New())]))).ShouldBe(["common.value.out_of_range /nodes/0/cameras"]);
        Problems(Snapshot($"{Linked},{Named(_hall)}")).ShouldBe(["common.value.not_allowed /nodes/0/cameras"]);
        Problems(Snapshot(Named(_hall, H.DoorA1, DeviceId.New()))).ShouldBe(["aut.target.not_camera /nodes/0/cameras/1", "aut.target.not_published /nodes/0/cameras/2"]);
        Problems($$"""{"id":"a","type":"bookmark",{{Linked}}}""").ShouldBe(["common.value.required /nodes/0/text"]);
        Problems($$$"""{"id":"a","type":"showOnScreens",{{{Linked}}},"to":{}}""").ShouldBe(["common.value.required /nodes/0/to"]);
        Problems(Show(more: ""","duration":"PT5S" """)).ShouldBe(["common.value.out_of_range /nodes/0/duration"]);
    }

    [Fact]
    public void AUT_U_209_A_picture_is_put_only_at_an_alarm_that_the_run_itself_knows()
    {
        IEnumerable<string> Problems(string nodes, string edges = "") => H.Compile(H.Document(d => Flow(d, nodes, edges))).Problems.Lines();
        const string Raise = """{"id":"raise","type":"raiseAlarm","text":"Gate","priority":250}""";

        Problems($"{Raise},{Snapshot(more: ""","alarm":"{{steps.raise.alarm}}" """)}", """{"from":"raise","to":"shot"}""").ShouldBeEmpty();
        Problems(Snapshot(more: $",\"alarm\":\"{Guid.NewGuid()}\"")).ShouldBe(["aut.alarm.not_of_run /nodes/0/alarm"]);
        Problems(Snapshot(more: ""","alarm":"{{trigger.device}}" """)).ShouldBe(["aut.alarm.not_of_run /nodes/0/alarm"]);

        // An alarm rule starts it, and the alarms say which alarm it was.
        IEnumerable<string> Called(string alarm) => H.Compile(H.Document(d =>
        {
            d["trigger"] = JsonNode.Parse("""{"kind":"called","parameters":[{"name":"alarm","type":"string"}]}""");
            d["concurrency"] = JsonNode.Parse("""{"policy":"parallel"}""");
            Flow(d, Snapshot(Named(_hall), $",\"alarm\":\"{alarm}\""));
        })).Problems.Lines();
        Called("{{trigger.alarm}}").ShouldBeEmpty();
        Called("{{trigger.parameters.alarm}}").ShouldBe(["aut.alarm.not_of_run /nodes/0/alarm"]);
    }

    [Fact]
    public async Task AUT_U_210_The_identity_needs_its_rights_on_the_cameras_when_it_is_published()
    {
        async Task<string[]> MissingAsync(string nodes) =>
            [.. (await H.ValidateAsync(H.Document(d => Flow(d, nodes)))).Select(p => $"{p.Severity} {p.Code} {p.Args.GetValueOrDefault("permission")}".Trim())];

        (await MissingAsync(Show(Named(_hall)))).ShouldBeEmpty();
        H.Rights.Denied.Add((H.Robot, "automations.showOnScreens", null));
        (await MissingAsync(Show(Named(_hall)))).ShouldBe(["Error aut.identity.missing_rights automations.showOnScreens"]);
        (await MissingAsync(Snapshot(Named(_hall)))).ShouldBeEmpty();

        H.Rights.Denied.Add((H.Robot, "video.live", _hall));
        (await MissingAsync(Snapshot(Named(_hall, _yard)))).ShouldBe(["Error aut.identity.missing_rights video.live"]);
        (await MissingAsync(Bookmark(Named(_hall)))).ShouldBeEmpty();
        H.Rights.Denied.Add((H.Robot, "video.playback", _hall));
        (await MissingAsync(Bookmark(Named(_hall)))).ShouldBe(["Error aut.identity.missing_rights video.playback"]);

        // Which door it will be is known in a run only.
        (await MissingAsync(Snapshot())).ShouldBe(["Warning aut.identity.missing_rights video.live"]);
        H.Registry.Cameras.Clear();
        (await MissingAsync(Snapshot())).ShouldBe(["Warning aut.step.no_camera"]);
    }

    [Fact]
    public async Task AUT_U_211_A_run_takes_a_picture_and_sets_a_bookmark_on_each_linked_camera()
    {
        await PublishedRunAsync($"{Snapshot()},{Bookmark()},{Tell("{{steps.shot.taken}} {{steps.shot.failed}} {{steps.mark.marked}}")}", """{"from":"shot","to":"mark"},{"from":"mark","to":"tell"}""");

        (await EndAsync()).ShouldBe("Succeeded");
        var pictures = _s.Effects.Done.OfType<PictureToTake>().ToList();
        pictures.Select(p => p.Camera).ShouldBe([_hall, _yard], ignoreOrder: true);
        pictures.ShouldAllBe(p => p.Identity == H.Robot && p.Alarm == null);
        _s.Effects.Done.OfType<BookmarkToSet>().Select(b => (b.Camera, b.Text)).ShouldBe([(_hall, "Forced"), (_yard, "Forced")], ignoreOrder: true);
        _s.Effects.Done.OfType<MessageToSend>().Single().Text.ShouldBe("2 0 2");
        var done = _s.Bodies<StepCompletedBody>(AutomationRecords.StepCompleted).First(b => b.Step == "shot");
        RunPictures.Read(done.Results[RunPictures.Key].AsString()).Select(p => p.Camera).ShouldBe([_hall, _yard], ignoreOrder: true);
    }

    [Fact]
    public async Task AUT_U_212_A_camera_that_fails_or_is_not_allowed_does_not_stop_the_others()
    {
        _s.Effects.Refuses = what => what is PictureToTake p && p.Camera == _hall ? Error.Conflict("video.camera.offline") : null;
        const string GoesOn = ",\"onFailure\":\"continue\"";
        const string Edge = """{"from":"shot","to":"tell"}""";
        await PublishedRunAsync($"{Snapshot(more: GoesOn)},{Tell("{{steps.shot.taken}} {{steps.shot.failed}}")}", Edge);
        (await EndAsync()).ShouldBe("Succeeded");
        _s.Effects.Done.OfType<MessageToSend>().Single().Text.ShouldBe("1 1");

        // The rights as they are now, not as they were when it was published.
        _s.Effects.Refuses = _ => null;
        H.Rights.Denied.Add((H.Robot, "video.live", _hall));
        _s.Request(_automation);
        (await EndAsync(2)).ShouldBe("Succeeded");
        _s.Effects.Done.OfType<PictureToTake>().Count(p => p.Camera == _hall).ShouldBe(0);
        _s.Effects.Done.OfType<MessageToSend>().Last().Text.ShouldBe("1 1");

        // A device that no camera sees.
        H.Registry.Cameras.Clear();
        var strict = await PublishAsync(Snapshot(), key: "strict");
        await _node!.ReloadAsync();
        _s.Request(strict);
        (await EndAsync(3)).ShouldBe("Failed aut.step.no_camera");
    }

    [Fact]
    public async Task AUT_U_213_What_is_shown_is_seen_by_those_it_is_for_with_the_cameras_they_may_see()
    {
        var bob = UserId.New();
        _s.Sessions.SignIn(_guard);
        _s.Sessions.SignIn(_guard, side: SessionSide.Configuration);
        _s.Sessions.SignIn(bob);
        await PublishedRunAsync($"{Show(more: ""","text":"Look","duration":"PT5M" """)},{Tell("{{steps.show.reached}}")}", """{"from":"show","to":"tell"}""");
        (await EndAsync()).ShouldBe("Succeeded");
        _s.Effects.Done.OfType<MessageToSend>().Single().Text.ShouldBe("1", "one session of the operation is hers");

        var (hers, his) = (new Caller(_guard, SessionId.New(), ClientKind.Desktop), new Caller(bob, SessionId.New(), ClientKind.Desktop));
        var shown = _node!.Panels.For(hers).ShouldHaveSingleItem();
        (shown.Text, shown.Automation, shown.Reached).ShouldBe(("Look", _automation, 1));
        _node.Panels.Find(hers, shown.Run, shown.Number).ShouldNotBeNull();
        _node.Panels.For(his).ShouldBeEmpty();
        _node.Panels.Find(his, shown.Run, shown.Number).ShouldBeNull();
        _node.Panels.Seen(hers, shown).ShouldBe([_hall, _yard], ignoreOrder: true);
        H.Rights.Denied.Add((_guard, "video.live", _hall));
        _node.Panels.Seen(hers, shown).ShouldBe([_yard]);

        // The next one of the same automation takes its place, and it goes when its time is over.
        var second = _s.Request(_automation);
        (await EndAsync(2)).ShouldBe("Succeeded");
        _node.Panels.For(hers).ShouldHaveSingleItem().Run.ShouldBe(second);
        await _s.PassAsync(TimeSpan.FromMinutes(5));
        _node.Panels.For(hers).ShouldBeEmpty();
    }

    [Fact]
    public async Task AUT_U_214_Nobody_signed_in_is_no_failure_and_a_text_needs_no_camera()
    {
        H.Registry.Cameras.Clear();
        await PublishedRunAsync(Show());
        (await EndAsync()).ShouldBe("Succeeded");
        _s.Bodies<ScreensShownBody>(AutomationRecords.ScreensShown).Single().ShouldSatisfyAllConditions(b => b.Reached.ShouldBe(0), b => b.Cameras.ShouldBeEmpty());

        var empty = await PublishAsync(Show(more: string.Empty), key: "empty");
        await _node!.ReloadAsync();
        _s.Request(empty);
        (await EndAsync(2)).ShouldBe("Failed aut.step.no_camera");
        H.Rights.Denied.Add((H.Robot, "automations.showOnScreens", null));
        _s.Request(_automation);
        (await EndAsync(3)).ShouldBe("Failed aut.identity.missing_rights");
        _s.Bodies<ScreensShownBody>(AutomationRecords.ScreensShown).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AUT_U_215_The_popups_name_the_run_and_a_node_that_starts_later_knows_them_as_restored()
    {
        await PublishedAsync(Show(more: ""","text":"Look","duration":"PT1H" """));
        var popups = _node!.ScreenPopups();
        var changes = 0;
        popups.Changed += _ => changes++;

        // Only now: what is shown is told once, and a run can be faster than this test.
        _s.Request(_automation);
        (await EndAsync()).ShouldBe("Succeeded");
        await _s.UntilAsync(() => changes > 0, "the popups are told");
        var hers = new Seat(_guard);
        var one = popups.OpenFor(hers).ShouldHaveSingleItem();
        var shown = _node.Panels.For(new Caller(_guard, SessionId.New(), ClientKind.Desktop)).Single();
        (popups.Kind, one.Id, one.Occasion, one.Restored).ShouldBe(("automation", _automation.Value, $"{shown.Run.Value:D}/{shown.Number}", false));
        popups.OpenFor(hers, Guid.NewGuid()).ShouldBeEmpty();
        popups.OpenFor(new Seat(UserId.New())).ShouldBeEmpty();

        await _s.PassAsync(TimeSpan.FromSeconds(5));
        await using var later = await EngineNode.CreateAsync(_s);
        var theirs = later.ScreenPopups();
        await later.Journal.CatchUpAsync(Harness.Ct);
        var again = theirs.OpenFor(hers).ShouldHaveSingleItem();
        (again.Occasion, again.Restored).ShouldBe((one.Occasion, true));
    }

    [Fact]
    public async Task AUT_U_217_The_next_node_does_not_take_a_picture_again_and_a_camera_that_hangs_ends_the_step()
    {
        _s.Effects.Hangs = true;
        await PublishedRunAsync(Snapshot(Named(_hall)));
        await _s.UntilAsync(() => _s.Effects.Asked.Count == 1, "the camera is asked");
        var stopping = _node!.StopAsync();
        await _s.UntilAsync(() => stopping.IsCompleted, "a camera that hangs holds the stop for some seconds only", TimeSpan.FromMilliseconds(200));
        _s.Effects.Hangs = false;
        await using var next = await EngineNode.CreateAsync(_s);
        next.TakeLease();
        (await EndAsync()).ShouldBe("Failed aut.step.outcome_unknown");
        _s.Effects.Asked.Count.ShouldBe(1);

        _s.Effects.Hangs = true;
        _s.Request(_automation);
        await _s.UntilAsync(() => _s.Ended().Count == 2, "it does not wait for ever", TimeSpan.FromMilliseconds(200));
        _s.Ended()[^1].ShouldBe("Failed aut.step.timed_out");
    }

    [Fact]
    public async Task AUT_U_230_A_picture_that_is_taken_while_the_node_stops_is_noted_and_the_next_node_goes_on_after_it()
    {
        var camera = new TaskCompletionSource();
        _s.Effects.Answers = camera.Task;
        await PublishedRunAsync($"{Snapshot(Named(_hall))},{Bookmark(Named(_hall))}", """{"from":"shot","to":"mark"}""");
        await _s.UntilAsync(() => _s.Effects.Asked.Count == 1, "the camera is asked");

        var stopping = _node!.StopAsync();
        stopping.IsCompleted.ShouldBeFalse("the camera may still answer");
        camera.SetResult();
        await stopping;
        _s.Log.Kinds()[^1].ShouldBe("stepCompleted");
        _s.Effects.Asked.Count.ShouldBe(1, "a node that stops begins no other step");

        await using var next = await EngineNode.CreateAsync(_s);
        next.TakeLease();
        (await EndAsync()).ShouldBe("Succeeded");
        _s.Effects.Asked.Count.ShouldBe(2, "one picture, one bookmark");
    }

    [Fact]
    public async Task AUT_U_232_A_stop_between_the_note_and_the_question_still_asks_the_camera()
    {
        Task? stopping = null;
        _s.Log.Written = r => stopping ??= r.Kind == AutomationRecords.StepStarted ? _node!.StopAsync() : null;
        await PublishedRunAsync($"{Snapshot(Named(_hall))},{Bookmark(Named(_hall))}", """{"from":"shot","to":"mark"}""");
        await _s.UntilAsync(() => stopping is { IsCompleted: true }, "the node stops");
        _s.Log.Kinds()[^2..].ShouldBe(["stepStarted", "stepCompleted"]);
        _s.Effects.Asked.Count.ShouldBe(1, "a node that stops begins no other step");

        await using var next = await EngineNode.CreateAsync(_s);
        next.TakeLease();
        (await EndAsync()).ShouldBe("Succeeded");
        _s.Effects.Asked.Count.ShouldBe(2, "one picture, one bookmark");
    }

    private static string Tell(string text) => $$$"""{"id":"tell","type":"notify","recipients":{"users":["{{{_guard}}}"]},"subject":"x","text":"{{{text}}}"}""";

    private async Task PublishedRunAsync(string nodes, string edges = "")
    {
        await PublishedAsync(nodes, edges);
        _s.Request(_automation);
    }

    private async Task PublishedAsync(string nodes, string edges = "")
    {
        _automation = await PublishAsync(nodes, edges);
        _node = await EngineNode.CreateAsync(_s);
        _node.TakeLease();
    }

    private sealed class Seat(UserId user) : ICurrentUser
    {
        public bool IsAuthenticated => true;

        public UserId UserId => user;

        public SessionId SessionId { get; } = SessionId.New();

        public ClientKind ClientKind => ClientKind.Desktop;

        public bool IsAdministrator => false;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => throw new NotSupportedException();

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) => throw new NotSupportedException();
    }
}
