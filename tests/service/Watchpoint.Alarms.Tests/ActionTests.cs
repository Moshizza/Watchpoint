using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Actions;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Alarms.Internal.Storage;
using Watchpoint.Commands.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Logging;
using Xunit;
using AlarmActor = Watchpoint.Alarms.Contracts.AlarmActor;

namespace Watchpoint.Alarms.Tests;

/// <summary>Alarm actions (spec ALM §14–§15): the runner over inline partitions, fake CMD and identity.</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class ActionTests : IDisposable
{
    private static readonly DateTimeOffset _t0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly UserId _identity = UserId.From(Guid.Parse("00000000-0000-0000-0000-0000000000a5"));
    private readonly Harness _h = new();
    private readonly RuleSet _rules = new();
    private readonly FakePartitions _partitions = new(_t0);
    private readonly FakeTimeProvider _time = new(_t0);
    private readonly RecordingHook _hook = new();
    private readonly FakeCommands _commands = new();
    private readonly AlarmPopupChannel _popups = new();
    private readonly LogCollector _logs = new();
    private readonly ILoggerFactory _loggers;
    private readonly AlarmMetrics _metrics = new();
    private readonly AlarmRuntime _runtime;
    private readonly AlarmService _service;

    public ActionTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWatchpointPipeline(new ConfigurationBuilder().Build());
        var registry = services.BuildServiceProvider().GetRequiredService<ILogRecordTypeRegistry>();
        var codec = new AlarmRecordCodec(registry);
        codec.Register();
        _loggers = LoggerFactory.Create(b => b.AddProvider(_logs));
        var runner = new AlarmActionRunner(
            [new CommandActionHandler(new FixedIdentity(), _commands), new PopupActionHandler(_popups)],
            _partitions, _time, _metrics, _loggers.CreateLogger<AlarmActionRunner>());
        _runtime = new AlarmRuntime(_rules, codec, registry, notifications: _hook, actions: runner);
        _service = new AlarmService(_runtime, new FakeOperations(new AlarmActionHandler(_runtime, new AlarmActionRights(new FakeRights()), _time), _partitions), new AlarmActionRights(new FakeRights()), _time);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _loggers.Dispose();
        _logs.Dispose();
        _metrics.Dispose();
    }

    [Fact]
    public async Task ALM_U_115_Action_Command_via_CMD_with_AlarmAction_issuer_and_correlation()
    {
        var rule = Use(Action(AlarmActionOn.Raised, AlarmActionKind.Command, """{ "target": "source", "command": "lockable.lock", "arguments": { "force": true } }"""),
            Action(AlarmActionOn.Raised, AlarmActionKind.Command, $$"""{ "target": { "deviceId": "{{Ids.D2.Value}}" }, "command": "lockable.unlock" }"""),
            Action(AlarmActionOn.Raised, AlarmActionKind.Command, $$"""{ "target": { "selector": { "types": ["ac.door"], "tagsAny": ["{{Ids.Vip.Value}}"] } }, "command": "doorMode.setMode", "arguments": { "mode": "locked" } }"""));
        var alarm = Raise(rule, Ids.D1);

        _partitions.Effects.Count.ShouldBe(3);
        _partitions.Effects.ShouldAllBe(e => e.Class == SideEffectClass.AlarmAction && e.Kind == "alarm.command" && e.Timeout >= AlarmActionRunner.Timeout);
        await RunEffects();

        _commands.Requests.Count.ShouldBe(3);
        var first = _commands.Requests[0];
        first.Target.ShouldBe(new CommandTargetSpec.Device(Ids.D1));
        first.Path.Value.ShouldBe("lockable.lock");
        first.Arguments.GetProperty("force").GetBoolean().ShouldBeTrue();
        first.Issuer.ShouldBe(new CommandIssuer.AlarmAction(alarm.Id, rule.Id, _identity));
        first.Issuer.Identity.ShouldBe(_identity);
        first.Correlation!.Alarm.ShouldBe(alarm.Id);
        _commands.Requests[1].Target.ShouldBe(new CommandTargetSpec.Device(Ids.D2));
        _commands.Requests[1].Arguments.EnumerateObject().ShouldBeEmpty();
        var selector = _commands.Requests[2].Target.ShouldBeOfType<CommandTargetSpec.Selector>().Query;
        selector.Types!.Select(t => t.Value).ShouldBe(["ac.door"]);
        selector.TagsAny.ShouldBe([Ids.Vip]);

        var executed = Executed();
        executed.Select(d => (d.GetProperty("action").GetInt32(), d.GetProperty("outcome").GetString())).ShouldBe([(0, "succeeded"), (1, "succeeded"), (2, "succeeded")]);
        executed[0].GetProperty("on").GetString().ShouldBe("raised");
        executed[0].GetProperty("kind").GetString().ShouldBe("command");
        _partitions.Records.Where(r => r.Kind == "alarm.actionExecuted").ShouldAllBe(r => r.Corr.Alarm == alarm.Id && r.Dev == Ids.D1);
        _partitions.Records.Select(r => r.Id).ShouldBeUnique();

        // Parameters that do not match the kind: the rule does not compile.
        var problems = _h.Compiler.Compile(Harness.Rule(_forced, key: "bad") with
        {
            Actions =
            [
                Action(AlarmActionOn.Raised, AlarmActionKind.Command, """{ "target": "nowhere", "command": "lockable.lock" }"""),
                Action(AlarmActionOn.Raised, AlarmActionKind.Command, """{ "target": "source", "command": "" }"""),
                Action(AlarmActionOn.Raised, AlarmActionKind.Popup, """{ "userGroups": ["x"] }"""),
            ],
        }).Problems;
        problems.Select(p => p.Code + " " + p.Path).ShouldBe(
        [
            AlarmErrors.RuleActionInvalid + " /actions/0/parameters/target", AlarmErrors.RuleActionInvalid + " /actions/1/parameters/command",
            AlarmErrors.RuleActionInvalid + " /actions/2/parameters/userGroups",
        ]);
    }

    [Theory]
    [InlineData("{}", null)]
    [InlineData("""{ "channels": [], "recipients": [], "template": "" }""", null)]
    [InlineData("""{ "recipients": [{ "user": "ID" }, { "group": "ID" }, { "contact": "ID" }, { "roster": "ID" }, { "address": { "channel": "email", "value": "a@site.test" } }] }""", null)]
    [InlineData("""{ "recipients": ["ID"] }""", "/recipients/0")]
    [InlineData("""{ "recipients": [{ "user": "ID" }, { "group": "Guards" }] }""", "/recipients/1")]
    [InlineData("""{ "recipients": [{ "user": "ID", "group": "ID" }] }""", "/recipients/0")]
    [InlineData("""{ "recipients": [{ "address": { "channel": "email" } }] }""", "/recipients/0")]
    [InlineData("""{ "recipients": "ID" }""", "/recipients")]
    [InlineData("""{ "channels": "email" }""", "/channels")]
    public void ALM_U_229_A_recipient_that_cannot_be_read_is_refused_and_a_stored_rule_goes_on(string parameters, string? path)
    {
        var rule = Harness.Rule(_forced, key: "notify") with { Actions = [Action(AlarmActionOn.Raised, AlarmActionKind.Notify, parameters.Replace("ID", "0198c1a0-0000-7000-8000-000000000001", StringComparison.Ordinal))] };
        _h.Compiler.Compile(rule).Problems.Select(p => (p.Code, p.Path)).ShouldBe(path is null ? [] : [(AlarmErrors.RuleActionInvalid, "/actions/0/parameters" + path)]);
        _h.Compiler.Compile(rule, stored: true).Success.ShouldBeTrue();
    }

    [Fact]
    public async Task ALM_U_116_Action_Notify_is_in_the_record_of_its_transition()
    {
        var rule = Use(Action(AlarmActionOn.Acknowledged, AlarmActionKind.Notify, """{ "channels": ["email"], "recipients": [{ "group": "0198c1a0-0000-7000-8000-000000000001" }], "template": "alarm" }"""));
        var alarm = Raise(rule, Ids.D1);
        Asked("alarm.raised").ShouldBeNull("notify runs on acknowledged only");

        (await _service.AcknowledgeAsync(alarm.Id, new AlarmActor(UserId.New(), SessionId.New(), ClientKind.Web), Ct)).IsSuccess.ShouldBeTrue();

        var asked = Asked("alarm.acknowledged").ShouldNotBeNull();
        (asked.Alarm.Id, asked.Alarm.State).ShouldBe((alarm.Id, AlarmState.Acknowledged));
        var item = asked.Items.ShouldHaveSingleItem();
        item.Action.ShouldBe(0);
        item.Parameters!.Value.GetProperty("template").GetString().ShouldBe("alarm");
        _partitions.Effects.ShouldBeEmpty("it is sent once the record is in the log, not from here");
        _hook.Tries.ShouldBe(0);
    }

    [Fact]
    public void ALM_U_118_Actions_skipped_during_recovery()
    {
        var rule = Use(Action(AlarmActionOn.Raised, AlarmActionKind.Command, _open), Action(AlarmActionOn.Raised, AlarmActionKind.Notify, "{}"));
        var recovering = new FakeEmitter(Partitioning.Of(Ids.D1), _t0, _partitions.Records, recovering: true, effects: _partitions.Effects);

        // The evaluation of replayed records raises again: the record goes out, the command does not. A record the log has already is not
        // written a second time; one it does not have was never sent, so its message goes out with it.
        _runtime.Handle(recovering, [new AlarmRequest.Raise(rule.Id, Ids.D1, _t0, true, 400, "event")]);

        _partitions.Effects.ShouldBeEmpty();
        Asked("alarm.raised").ShouldNotBeNull();

        // Out of recovery, the same transition runs it.
        Raise(rule, Ids.D2);
        _partitions.Effects.ShouldHaveSingleItem().Kind.ShouldBe("alarm.command");
    }

    [Fact]
    public void ALM_U_148_A_transition_applied_after_the_replay_runs_no_command_but_is_notified()
    {
        var rule = Use(Action(AlarmActionOn.Raised, AlarmActionKind.Command, _open), Action(AlarmActionOn.Raised, AlarmActionKind.Notify, "{}"));
        var after = new FakeEmitter(Partitioning.Of(Ids.D1), _t0, _partitions.Records, effects: _partitions.Effects);

        // The request comes from a replayed record; the partition no longer replays when it is applied (ALM §9).
        _runtime.Handle(after, [new AlarmRequest.Raise(rule.Id, Ids.D1, _t0, true, 400, "event")]);

        _partitions.Records.Select(r => r.Kind).ShouldBe(["alarm.raised"]);
        _partitions.Effects.ShouldBeEmpty();
        Asked("alarm.raised").ShouldNotBeNull("the alarm was in no log before: nobody was told");
    }

    [Fact]
    public async Task ALM_U_119_Action_failure_recorded_in_timeline()
    {
        var rule = Use(Action(AlarmActionOn.Raised, AlarmActionKind.Command, """{ "target": "source", "command": "lockable.lock" }"""),
            Action(AlarmActionOn.Raised, AlarmActionKind.Command, """{ "target": "source", "command": "lockable.unlock" }"""));
        _commands.Respond = r => r.Path.Value == "lockable.lock"
            ? Task.FromResult<Result<CommandAccepted>>(Error.Forbidden("commands.forbidden", ("permission", "commands.lockable.lock")))
            : throw new InvalidOperationException("driver exploded");
        var alarm = Raise(rule, Ids.D1);

        await RunEffects();

        var executed = Executed();
        executed[0].GetProperty("outcome").GetString().ShouldBe("failed");
        executed[0].GetProperty("error").GetString().ShouldBe("commands.forbidden");
        executed[1].GetProperty("outcome").GetString().ShouldBe("failed");
        executed[1].GetProperty("error").GetString().ShouldBe(AlarmErrors.ActionFailed);
        _logs.WithEventId(2630).Count().ShouldBe(2);
        _logs.WithEventId(2632).ShouldHaveSingleItem().Exception.ShouldBeOfType<InvalidOperationException>();
        _runtime.Find(alarm.Id)!.State.ShouldBe(AlarmState.Active, "a failed action changes nothing else");

        // A system alarm has no source: a command on "source" fails without reaching CMD.
        var handler = new CommandActionHandler(new FixedIdentity(), _commands);
        var none = await handler.ExecuteAsync(new AlarmActionRequest(alarm with { Source = new AlarmSource(null) }, rule, rule.Actions[0], 0, alarm.RaisedAt), Ct);
        none.Error.Code.Value.ShouldBe(AlarmErrors.ActionNoSource);
        _commands.Requests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task ALM_U_120_Action_timeout()
    {
        var never = new TaskCompletionSource<Result<CommandAccepted>>();
        CancellationToken seen = default;
        _commands.Respond = r =>
        {
            seen = _commands.LastToken;
            return never.Task;
        };
        var rule = Use(Action(AlarmActionOn.Raised, AlarmActionKind.Command, """{ "target": "source", "command": "lockable.lock" }"""));
        Raise(rule, Ids.D1);

        var running = _partitions.Effects.Single().Run(Ct);
        _time.Advance(AlarmActionRunner.Timeout - TimeSpan.FromSeconds(1));
        running.IsCompleted.ShouldBeFalse();
        _time.Advance(TimeSpan.FromSeconds(1));
        await running;

        var executed = Executed().ShouldHaveSingleItem();
        executed.GetProperty("outcome").GetString().ShouldBe("timedOut");
        executed.GetProperty("error").GetString().ShouldBe(AlarmErrors.ActionTimeout);
        seen.IsCancellationRequested.ShouldBeTrue("the handler is told to stop");
    }

    [Theory]
    [InlineData(AlarmActionKind.Snapshot, """{ "cameras": "linked" }""", null)]
    [InlineData(AlarmActionKind.Snapshot, """{ "cameras": ["0197a000-0000-7000-8000-000000000001"] }""", null)]
    [InlineData(AlarmActionKind.Snapshot, "{}", "/cameras")]
    [InlineData(AlarmActionKind.Snapshot, """{ "cameras": "all" }""", "/cameras")]
    [InlineData(AlarmActionKind.Snapshot, """{ "cameras": [] }""", "/cameras")]
    [InlineData(AlarmActionKind.Snapshot, """{ "cameras": ["x"] }""", "/cameras")]
    [InlineData(AlarmActionKind.Bookmark, """{ "cameras": "linked", "text": "Forced" }""", null)]
    [InlineData(AlarmActionKind.Bookmark, """{ "cameras": "linked", "text": " " }""", "/text")]
    [InlineData(AlarmActionKind.Bookmark, """{ "cameras": "linked" }""", "/text")]
    public void ALM_U_259_The_parameters_of_pictures_and_bookmarks_are_checked(AlarmActionKind kind, string parameters, string? wrong) =>
        AlarmActionParameters.Check(Action(AlarmActionOn.Raised, kind, parameters)).ShouldBe(wrong);

    [Fact]
    public async Task ALM_U_260_Pictures_and_bookmarks_are_made_for_every_camera_with_the_rights_of_the_action_identity()
    {
        var video = new FakeVideo();
        var alarm = Raise(Use(Action(AlarmActionOn.Raised, AlarmActionKind.Popup, "{}")), Ids.D1);
        DeviceId[] linked = [DeviceId.New(), DeviceId.New()];
        async Task<Result> RunAsync(AlarmActionKind kind, string parameters, IReadOnlyList<DeviceId> cameras) =>
            await new VideoActionHandler(kind, new FixedIdentity(), () => video).ExecuteAsync(
                new AlarmActionRequest(alarm with { LinkedCameras = cameras }, null!, Action(AlarmActionOn.Raised, kind, parameters), 0, _at), Ct);

        (await RunAsync(AlarmActionKind.Snapshot, """{ "cameras": "linked" }""", linked)).IsSuccess.ShouldBeTrue();
        video.Done.ShouldBe([$"picture {alarm.Id} {linked[0]} {_identity}", $"picture {alarm.Id} {linked[1]} {_identity}"], ignoreOrder: true);
        video.Done.Clear();
        (await RunAsync(AlarmActionKind.Bookmark, $$"""{ "cameras": ["{{linked[1].Value}}"], "text": " Forced " }""", [])).IsSuccess.ShouldBeTrue();
        video.Done.ShouldBe([$"bookmark {alarm.Id} {linked[1]} {_at:O} Forced {_identity}"]);
        video.Done.Clear();
        (await RunAsync(AlarmActionKind.Snapshot, """{ "cameras": "linked" }""", [])).Error.Code.Value.ShouldBe(AlarmErrors.ActionNoCamera);

        // One camera that fails does not keep the others from their picture.
        video.Fails = linked[0];
        (await RunAsync(AlarmActionKind.Snapshot, """{ "cameras": "linked" }""", linked)).Error.Code.Value.ShouldBe("video.camera.offline");
        video.Done.Count.ShouldBe(2);
        new VideoActionHandler(AlarmActionKind.Snapshot, new FixedIdentity(), () => null).Available.ShouldBeFalse("without video the kind is ignored with a warning");
    }

    [Fact]
    public async Task ALM_U_121_Action_identity_created_at_first_start()
    {
        var store = new InMemoryAlarmRuleStore();
        var users = new Users();
        using (var identity = new AlarmActionIdentity(store, _loggers.CreateLogger<AlarmActionIdentity>(), users))
        {
            identity.Available.ShouldBeTrue();
            var id = await identity.GetAsync(Ct);

            var user = users.Get(id).Value;
            user.Login.ShouldBe(AlarmActionIdentity.Login);
            user.DisplayName.ShouldBe("Alarm actions");
            user.Kind.ShouldBe(UserKind.Script);
            user.AuthSource.ShouldBe(AuthSource.None);
            user.Administrator.ShouldBeFalse();
            (await store.GetSettingAsync(AlarmActionIdentity.SettingKey, Ct)).ShouldBe($"\"{id.Value}\"");
            (await identity.GetAsync(Ct)).ShouldBe(id);
            _logs.WithEventId(2633).ShouldHaveSingleItem();
        }

        // A restart finds it in the setting; a lost setting finds the user by login. Never a second user.
        using (var restarted = new AlarmActionIdentity(store, _loggers.CreateLogger<AlarmActionIdentity>(), users))
        {
            await restarted.GetAsync(Ct);
        }

        using (var lost = new AlarmActionIdentity(new InMemoryAlarmRuleStore(), _loggers.CreateLogger<AlarmActionIdentity>(), users))
        {
            await lost.GetAsync(Ct);
        }

        users.Created.ShouldBe(1);

        // Without a user directory, command actions are unavailable (ignored with a warning, ALM-U-122).
        using var none = new AlarmActionIdentity(store, _loggers.CreateLogger<AlarmActionIdentity>());
        none.Available.ShouldBeFalse();
        new CommandActionHandler(none, _commands).Available.ShouldBeFalse();
        new CommandActionHandler(new FixedIdentity()).Available.ShouldBeFalse("no CMD module");
    }

    [Fact]
    public void ALM_U_122_Unavailable_action_kinds_ignored_with_warning()
    {
        var rule = Use(Action(AlarmActionOn.Raised, AlarmActionKind.Automation, """{ "automationId": "x" }"""),
            Action(AlarmActionOn.Raised, AlarmActionKind.Snapshot, """{ "cameras": "linked" }"""),
            Action(AlarmActionOn.Raised, AlarmActionKind.Bookmark, """{ "cameras": "linked", "text": "t" }"""),
            Action(AlarmActionOn.Raised, AlarmActionKind.Script, """{ "scriptId": "s", "function": "f" }"""),
            Action(AlarmActionOn.Raised, AlarmActionKind.Popup, "{}"));
        var alarm = Raise(rule, Ids.D1);

        _partitions.Effects.ShouldHaveSingleItem().Kind.ShouldBe("alarm.popup");
        _logs.WithEventId(2631).Select(l => l.RenderedMessage).ShouldBe(
            _unavailableKinds.Select(k => $"Alarm action {k} for {alarm.Id.Value} ignored: its module is not available"));
        _logs.WithEventId(2631).ShouldAllBe(l => l.Level == LogLevel.Warning);
        _partitions.Records.Select(r => r.Kind).ShouldBe(["alarm.raised"], "nothing on the timeline");
    }

    private const string _open = """{ "target": "source", "command": "lockable.lock" }""";

    private AlarmNotifications? Asked(string kind) => _partitions.Records.Single(r => r.Kind == kind).Body.Deserialize<AlarmTransitionBody>(AlarmJson.Options)!.Notify is { } notify
        ? notify.Deserialize(AlarmJson.Info<AlarmNotifications>())
        : null;

    private static readonly string[] _unavailableKinds = ["Automation", "Snapshot", "Bookmark", "Script"];

    private static readonly RuleTrigger _forced = new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Immediate());

    private static AlarmActionSpec Action(AlarmActionOn on, AlarmActionKind kind, string parameters) => new(on, kind, JsonDocument.Parse(parameters).RootElement.Clone());

    private AlarmRule Use(params AlarmActionSpec[] actions) => Use(Harness.Rule(_forced, key: "forced") with { Actions = actions });

    private AlarmRule Use(AlarmRule rule)
    {
        _h.Load(rule);
        _rules.Replace(RuleIndex.Build(_h.IndexRules));
        return rule;
    }

    private Alarm Raise(AlarmRule rule, DeviceId device)
    {
        var emitter = new FakeEmitter(Partitioning.Of(device), _t0, _partitions.Records, effects: _partitions.Effects);
        _runtime.Handle(emitter, [new AlarmRequest.Raise(rule.Id, device, _t0, false, 400, "event")]);
        return _runtime.Partitions.SelectMany(p => p.All).Single(a => a.RuleId == rule.Id && a.Source.Device == device && a.IsOpen);
    }

    private async Task RunEffects()
    {
        foreach (var effect in _partitions.Effects.ToList())
        {
            await effect.Run(Ct);
        }
    }

    private List<JsonElement> Executed() =>
        [.. _partitions.Records.Where(r => r.Kind == "alarm.actionExecuted")
            .Select(r => r.Body.Deserialize<AlarmTransitionBody>(AlarmJson.Options)!.Detail!.Value)
            .OrderBy(d => d.GetProperty("action").GetInt32())];

    private static readonly DateTimeOffset _at = new(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);

    private sealed class FakeVideo : IAlarmVideoActions
    {
        public List<string> Done { get; } = [];

        public DeviceId? Fails { get; set; }

        public Task<Result> TakePictureAsync(AlarmId alarm, DeviceId camera, UserId identity, CancellationToken ct) => Do($"picture {alarm} {camera} {identity}", camera);

        public Task<Result> SetBookmarkAsync(AlarmId alarm, DeviceId camera, DateTimeOffset at, string text, UserId identity, CancellationToken ct) =>
            Do($"bookmark {alarm} {camera} {at:O} {text} {identity}", camera);

        private Task<Result> Do(string what, DeviceId camera)
        {
            Done.Add(what);
            return Task.FromResult(camera == Fails ? Result.Failure(Error.Unavailable("video.camera.offline")) : Result.Success());
        }
    }

    private sealed class FixedIdentity : IAlarmActionIdentity
    {
        public bool Available => true;

        public Task<UserId> GetAsync(CancellationToken ct) => Task.FromResult(_identity);
    }

    private sealed class FakeCommands : ICommandService
    {
        public List<CommandRequest> Requests { get; } = [];

        public CancellationToken LastToken { get; private set; }

        public Func<CommandRequest, Task<Result<CommandAccepted>>> Respond { get; set; } =
            _ => Task.FromResult<Result<CommandAccepted>>(new CommandAccepted(CommandId.New(), false, CommandState.Requested, 1));

        public Task<Result<CommandAccepted>> RequestAsync(CommandRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            LastToken = ct;
            return Respond(request);
        }

        public Task<Result> CancelAsync(CommandId id, CommandIssuer actor, CancellationToken ct, Guid? operation = null) => throw new NotSupportedException();

        public Task<Result> ApproveAsync(CommandId id, UserId approver, SessionId session, CancellationToken ct, Guid? operation = null) => throw new NotSupportedException();

        public Task<Result> RejectAsync(CommandId id, UserId approver, string reason, CancellationToken ct, Guid? operation = null) => throw new NotSupportedException();

        public Result<Command> Get(CommandId id) => throw new NotSupportedException();

        public Result<Page<Command>> List(CommandListQuery query, PageRequest page) => throw new NotSupportedException();

        public IReadOnlyList<AvailableCommand> GetAvailable(DeviceId device, CommandIssuer who) => throw new NotSupportedException();

        public Result<CommandGroup> GetGroup(CommandId id) => throw new NotSupportedException();

        public Task<Result<CommandAccepted>> RetryFailedAsync(CommandId id, CommandIssuer issuer, string? reason, string? stepUpToken, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class Users : IUserDirectory
    {
        private readonly Dictionary<UserId, User> _users = [];

#pragma warning disable CS0067 // never raised: no test needs a user change notification
        public event EventHandler<UserChangedEventArgs>? Changed;
#pragma warning restore CS0067

        public int Created { get; private set; }

        public Result<User> Get(UserId id) => _users.TryGetValue(id, out var u) ? u : Error.NotFound("identity.user.not_found", ("id", id));

        public Result<User> FindByLogin(string login) =>
            _users.Values.FirstOrDefault(u => u.Login == login) is { } found ? found : Error.NotFound("identity.user.not_found", ("login", login));

        public Page<User> Query(UserQuery query, PageRequest page) => new([.. _users.Values], null);

        public Task<Result<UserId>> CreateAsync(NewUser user, string? initialPassword, Watchpoint.Identity.Contracts.ChangeContext ctx, CancellationToken ct)
        {
            Created++;
            var id = UserId.New();
            _users[id] = new User(id, user.Login, user.DisplayName, null, null, "en", null, user.Kind, true, user.Administrator, user.AuthSource, null, null, null, null,
                new HashSet<ClientKind>(), [], SessionPolicy.Default, MfaPolicy.Inherit, null, false, null, user.Notes, 1);
            return Task.FromResult<Result<UserId>>(id);
        }

        public Task<Result> UpdateAsync(UserId id, UserUpdate update, long expectedVersion, Watchpoint.Identity.Contracts.ChangeContext ctx, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Result> DeleteAsync(UserId id, Watchpoint.Identity.Contracts.ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> SetPasswordAsync(UserId id, string newPassword, bool mustChange, Watchpoint.Identity.Contracts.ChangeContext ctx, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Result> ChangeOwnPasswordAsync(UserId id, string current, string newPassword, SessionId? currentSession, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
