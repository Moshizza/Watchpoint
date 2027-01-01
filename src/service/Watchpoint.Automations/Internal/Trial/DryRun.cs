using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Compile;
using Watchpoint.Automations.Internal.Control;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Commands.Contracts;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Automations.Internal.Trial;

/// <summary>What becomes of a step in a dry run.</summary>
internal enum TrialOutcome
{
    /// <summary>It does what it should; the condition of a <c>waitUntil</c> holds.</summary>
    Succeeded,

    /// <summary>It fails.</summary>
    Failed,

    /// <summary>Its time runs out; nobody answers a question.</summary>
    TimedOut,
}

/// <summary>What the tester says that a step gives.</summary>
/// <param name="Outcome">What becomes of it.</param>
/// <param name="Answer">The answer to its question.</param>
internal sealed record TrialAnswer(TrialOutcome Outcome, string? Answer = null);

/// <summary>Something that the dry run supposed, because the request did not say it: whoever reads the trace must not take it for a proof.</summary>
/// <param name="What">What it is about.</param>
/// <param name="Name">The step, the value of the trigger, or the calendar.</param>
internal sealed record TrialAssumption(TrialSubject What, string? Name = null);

/// <summary>What a dry run supposes.</summary>
internal enum TrialSubject
{
    /// <summary>A step did what it should, or nobody answered its question.</summary>
    Step,

    /// <summary>A value of the trigger that the flow asks for is empty.</summary>
    TriggerValue,

    /// <summary>The condition of the trigger holds.</summary>
    TriggerCondition,

    /// <summary>A calendar that does not exist is never active.</summary>
    Calendar,

    /// <summary>The device of the trigger stays as it is now, also after a wait.</summary>
    DeviceState,
}

/// <summary>What a step would have done.</summary>
internal abstract record TrialEffect
{
    private TrialEffect()
    {
    }

    /// <summary>A command.</summary>
    /// <param name="Request">The command.</param>
    /// <param name="Devices">The devices it goes to.</param>
    /// <param name="Refused">Those that would refuse it: the identity has no right there, they do not know it, or they are not there; without a name when the identity may not see
    /// that one is.</param>
    internal sealed record Command(CommandRequest Request, IReadOnlyList<Device> Devices, IReadOnlyList<(DeviceId Id, string? Name)> Refused) : TrialEffect;

    /// <summary>An alarm, a message or the start of another automation.</summary>
    /// <param name="Request">What it asks for.</param>
    internal sealed record Other(EffectRequest Request) : TrialEffect;

    /// <summary>Something with cameras.</summary>
    /// <param name="Request">What it asks for.</param>
    /// <param name="Cameras">The cameras.</param>
    internal sealed record Films(EffectRequest.OnCameras Request, FoundCameras Cameras) : TrialEffect;

    /// <summary>A question.</summary>
    /// <param name="Asked">The question.</param>
    internal sealed record Asks(Question Asked) : TrialEffect;
}

/// <summary>A step of a dry run.</summary>
/// <param name="Number">Its number in the run.</param>
/// <param name="Id">The step.</param>
/// <param name="StartedAt">When it began, on the clock of the dry run.</param>
internal sealed record TrialStep(int Number, string Id, DateTimeOffset StartedAt)
{
    /// <summary>Gets when it ended; <see langword="null"/>: the run ended first.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>Gets the branch it took.</summary>
    public string? Branch { get; init; }

    /// <summary>Gets why it failed.</summary>
    public string? Error { get; init; }

    /// <summary>Gets the step in the flows it holds that failed.</summary>
    public string? Cause { get; init; }

    /// <summary>Gets what it gave the flow: results and variables.</summary>
    public IReadOnlyDictionary<string, WpValue> Values { get; init; } = new Dictionary<string, WpValue>();

    /// <summary>Gets what it would have done.</summary>
    public IReadOnlyList<TrialEffect> Effects { get; init; } = [];
}

/// <summary>What a dry run gives.</summary>
/// <param name="Status">How it ended.</param>
/// <param name="Error">Why it did not succeed.</param>
/// <param name="Message">What the flow says at its end.</param>
/// <param name="StartedAt">When it began.</param>
/// <param name="EndedAt">When it ended, on its own clock.</param>
/// <param name="Steps">Its first steps, at most <see cref="DryRun.MaxTraced"/>.</param>
/// <param name="StepCount">All of its steps.</param>
/// <param name="Alarm">The alarm that says that it failed.</param>
/// <param name="Assumed">What it supposed.</param>
internal sealed record Trial(RunStatus Status, string? Error, string? Message, DateTimeOffset StartedAt, DateTimeOffset EndedAt, IReadOnlyList<TrialStep> Steps, int StepCount, AlarmToRaise? Alarm,
    IReadOnlyList<TrialAssumption> Assumed);

/// <summary>
/// Goes through an automation without doing anything (spec AUT §8). It moves with the rules of every run (<see cref="RunLogic"/>), on a clock of its own that jumps to the
/// next moment something happens. Nothing here can send, record or change anything: this namespace gets only services that read, and test AUT-U-172 holds that.
/// </summary>
/// <param name="site">The devices and their types.</param>
/// <param name="device">The device of the trigger.</param>
/// <param name="zone">The time zone of the site.</param>
/// <param name="calendars">The calendars.</param>
/// <param name="rights">What the identity may.</param>
/// <param name="expressions">Makes the conditions that the tester decides.</param>
/// <param name="cameras">Finds the cameras of a step.</param>
/// <param name="time">The real clock: where the dry run begins, and how long it may take.</param>
internal sealed class DryRun(SiteTypes site, TriggerDevice device, SiteZone zone, IActiveCalendars calendars, IRightsEvaluator rights, IExpressionCompiler expressions, CameraFinder cameras, TimeProvider time)
{
    private readonly SiteTypes _site = site;
    private readonly TriggerDevice _device = device;
    private readonly SiteZone _zone = zone;
    private readonly IActiveCalendars _calendars = calendars;
    private readonly IRightsEvaluator _rights = rights;
    private readonly CameraFinder _cameras = cameras;
    private readonly TimeProvider _time = time;

    /// <summary>The most steps the trace has.</summary>
    public const int MaxTraced = 1000;

    /// <summary>The longest time a dry run takes.</summary>
    public static readonly TimeSpan MaxTime = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan _look = TimeSpan.FromMinutes(1);
    private static readonly PermissionCode _view = PermissionCode.FromTrusted("operate.devices.view");

    /// <summary>What a tester can say of a step.</summary>
    /// <param name="step">The step.</param>
    /// <returns>The outcomes; empty: the flow decides alone.</returns>
    public static IReadOnlyList<TrialOutcome> OutcomesOf(Step step) => step switch
    {
        Step.Command or Step.StartAutomation { Waits: true } => [TrialOutcome.Succeeded, TrialOutcome.Failed, TrialOutcome.TimedOut],
        Step.Effect => [TrialOutcome.Succeeded, TrialOutcome.Failed],
        Step.AskOperator or Step.WaitUntil => [TrialOutcome.Succeeded, TrialOutcome.TimedOut],
        _ => [],
    };

    /// <summary>Goes through an automation.</summary>
    /// <param name="compiled">The automation.</param>
    /// <param name="trigger">The values of <c>trigger</c>.</param>
    /// <param name="answers">What the tester says of steps.</param>
    /// <param name="reached">Of each step that shows something on screens, how many it is for now.</param>
    /// <param name="tester">The tester: they answer the questions, and see the values.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>What happened.</returns>
    public Trial Run(CompiledAutomation compiled, IReadOnlyDictionary<string, WpValue> trigger, IReadOnlyDictionary<string, TrialAnswer> answers, IReadOnlyDictionary<string, int> reached, (UserId Id, string Name) tester,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        ArgumentNullException.ThrowIfNull(trigger);
        ArgumentNullException.ThrowIfNull(answers);
        ArgumentNullException.ThrowIfNull(reached);
        return new Pass(this, WithDecided(compiled, answers), trigger, answers, reached, tester).Go(ct);
    }

    /// <summary>The automation with the conditions that the tester decides.</summary>
    private CompiledAutomation WithDecided(CompiledAutomation compiled, IReadOnlyDictionary<string, TrialAnswer> answers)
    {
        var decided = new Dictionary<string, CompiledExpression>(compiled.Expressions, StringComparer.Ordinal);
        foreach (var step in compiled.Automation.Steps.OfType<Step.WaitUntil>())
        {
            if (answers.TryGetValue(step.Id, out var answer))
            {
                decided[step.Path + "/condition"] = expressions.Compile(answer.Outcome == TrialOutcome.Succeeded ? "true" : "false", new ExpressionEnvironment(), ExpectedType.Bool).Expression!;
            }
        }

        return compiled with { Expressions = decided };
    }

    /// <summary>One dry run.</summary>
    private sealed class Pass
    {
        private readonly DryRun _owner;
        private readonly CompiledAutomation _compiled;
        private readonly IReadOnlyDictionary<string, TrialAnswer> _answers;
        private readonly IReadOnlyDictionary<string, int> _reached;
        private readonly string _tester;
        private readonly IReadOnlyList<UserId> _readers;
        private readonly DateTimeOffset _began;
        private readonly SortedDictionary<int, TrialStep> _steps = [];
        private readonly Dictionary<int, (DateTimeOffset At, string Strand, Step Step, StepResult Result)> _due = [];
        private readonly HashSet<TrialAssumption> _assumed = [];
        private RunState _run;
        private DateTimeOffset _now;

        public Pass(DryRun owner, CompiledAutomation compiled, IReadOnlyDictionary<string, WpValue> trigger, IReadOnlyDictionary<string, TrialAnswer> answers,
            IReadOnlyDictionary<string, int> reached, (UserId Id, string Name) tester)
        {
            (_owner, _compiled, _answers, _reached, _tester) = (owner, compiled, answers, reached, tester.Name);
            _readers = [compiled.Automation.Identity, tester.Id];
            _began = _now = owner._time.GetUtcNow();
            _run = new RunState(AutomationRunId.New(), compiled.Automation.Id, 0, [], _began, trigger,
                compiled.Automation.Variables.ToDictionary(v => v.Name, v => v.Initial, StringComparer.Ordinal), new Dictionary<string, WpValue>(), RunState.At(compiled.Graph.Start), RequestedAt: _began);
        }

        public Trial Go(CancellationToken ct)
        {
            var real = _owner._time.GetTimestamp();
            while (_run.Status == RunStatus.Running)
            {
                ct.ThrowIfCancellationRequested();
                if (_owner._time.GetElapsedTime(real) >= MaxTime)
                {
                    return Of(RunStatus.Failed, AutomationErrors.TestTooLong, null, null);
                }

                Move();
            }

            var alarm = _compiled.Automation.FailurePolicy == FailurePolicy.StopAndAlarm && _run.Status is RunStatus.Failed or RunStatus.TimedOut
                ? RunLogic.FailureOf(_compiled.Automation, _run.Id, _run.Error) : null;
            return Of(_run.Status, _run.Error, _run.Message, alarm);
        }

        private Trial Of(RunStatus status, string? error, string? message, AlarmToRaise? alarm)
        {
            if (_run.Trigger.ContainsKey("device") && _now > _began)
            {
                _assumed.Add(new TrialAssumption(TrialSubject.DeviceState));
            }

            return new Trial(status, error, message, _began, _now, [.. _steps.Values], _run.Steps, alarm, [.. _assumed.OrderBy(a => a.What).ThenBy(a => a.Name, StringComparer.Ordinal)]);
        }

        private void Move()
        {
            var objects = RunLogic.Objects(_run);
            objects["trigger"] = new Asked(objects["trigger"], name => _assumed.Add(new TrialAssumption(TrialSubject.TriggerValue, name)));
            if (_owner._device.Of(_run.Trigger, _now, _readers) is { } device)
            {
                objects["device"] = device;
            }

            var moves = RunLogic.Next(_compiled, _run, new FlowContext(_now, _owner._zone.Now, objects, _owner._calendars.IsActive));
            if (moves is [RunMove.Happens happens])
            {
                Happens(happens.Event);
                return;
            }

            foreach (var move in moves)
            {
                (string? Strand, Step? Step, IReadOnlyList<TrialEffect> Effects) begins = move switch
                {
                    RunMove.Sends s => (s.Strand, (Step)s.Step, s.Request is { } request ? [Command(request)] : []),
                    RunMove.Acts a => (a.Strand, a.Step, a.Effects.Select(TrialEffect (e) => e is EffectRequest.OnCameras films ? new TrialEffect.Films(films, _owner._cameras.Find(films, _compiled.Automation.Identity)) : new TrialEffect.Other(e)).ToList()),
                    _ => (null, null, []),
                };
                var (strand, step, effects) = begins;
                if (strand is not null && step is not null && _run.Strands[strand].Current is null)
                {
                    var number = _run.Steps + 1;
                    Happens(new RunEvent.StepStarted(strand, number, step.Id));
                    Trace(number, s => s! with { Effects = effects });
                    _due[number] = ResultOf(strand, step, effects);
                    return;
                }
            }

            if (_due.Where(d => d.Value.At <= _now).Select(d => (int?)d.Key).Order().FirstOrDefault() is { } done)
            {
                var (_, strand, step, result) = _due[done];
                _due.Remove(done);
                if (_run.Strands.GetValueOrDefault(strand)?.Current?.Number == done)
                {
                    Happens(RunLogic.Done(_compiled, _run, strand, step, result));
                }

                return;
            }

            // Nothing happens before the next of these moments.
            var next = _began + _compiled.Automation.Limits.MaxDuration;
            foreach (var at in _due.Values.Select(d => d.At).Concat(moves.OfType<RunMove.Waits>().Select(w => w.Looks && _now + _look < w.Until ? _now + _look : w.Until)))
            {
                next = at < next ? at : next;
            }

            _now = next > _now ? next : _now + TimeSpan.FromMilliseconds(1);
        }

        /// <summary>Something happens: the run goes on, and the trace has it.</summary>
        private void Happens(RunEvent what)
        {
            var steps = _run.Steps;
            _run = _run.After(what, _now);
            switch (what)
            {
                case RunEvent.StepStarted s:
                    Trace(s.Number, _ => new TrialStep(s.Number, s.Step, _now) { Effects = s.Question is { } asked ? [new TrialEffect.Asks(asked)] : [] });
                    if (s.Question is not null)
                    {
                        Answer(s.Number, s.Step);
                    }

                    break;
                case RunEvent.StepCompleted s:
                    foreach (var stopped in s.Stopped)
                    {
                        Trace(stopped.Number, t => t! with { EndedAt = _now, Error = stopped.Error });
                    }

                    Trace(s.Number, t => (t ?? new TrialStep(s.Number, s.Step, _now)) with { EndedAt = _now, Branch = s.Branch, Error = s.Error, Cause = s.Cause, Values = Values(s) });
                    break;
                case RunEvent.Finished { Step: { } last } f:
                    // A step that ends the run has begun with it, unless it was under way.
                    var number = _run.Strands.Values.FirstOrDefault(x => x.Next == last && x.Current is not null)?.Current!.Number;
                    if (number is null && f.Error != AutomationErrors.LimitsExceeded)
                    {
                        number = steps + 1;
                        _run = _run with { Steps = steps + 1 };
                    }

                    if (number is { } ended)
                    {
                        Trace(ended, t => (t ?? new TrialStep(ended, last, _now)) with { EndedAt = _now, Error = f.Error == AutomationErrors.FlowFailed ? null : f.Error });
                    }

                    break;
            }
        }

        private void Trace(int number, Func<TrialStep?, TrialStep> change)
        {
            if (_steps.TryGetValue(number, out var known) || _steps.Count < MaxTraced)
            {
                _steps[number] = change(known);
            }
        }

        private static Dictionary<string, WpValue> Values(RunEvent.StepCompleted done)
        {
            var values = done.Results.ToDictionary(r => $"steps.{done.Cause ?? done.Step}.{r.Key}", r => r.Value, StringComparer.Ordinal);
            foreach (var (name, value) in done.Vars)
            {
                values["vars." + name] = value;
            }

            return values;
        }

        private void Answer(int number, string step)
        {
            if (!_answers.TryGetValue(step, out var given))
            {
                _assumed.Add(new TrialAssumption(TrialSubject.Step, step));
            }
            else if (given.Answer is { } text)
            {
                _run = _run.After(new RunEvent.TaskAnswered(number, new GivenAnswer(default, _tester, text)), _now);
            }
        }

        /// <summary>What a step gives that would have done something, and when.</summary>
        private (DateTimeOffset, string, Step, StepResult) ResultOf(string strand, Step step, IReadOnlyList<TrialEffect> effects)
        {
            var given = _answers.GetValueOrDefault(step.Id);
            if (given is null)
            {
                _assumed.Add(new TrialAssumption(TrialSubject.Step, step.Id));
            }

            var outcome = given?.Outcome ?? TrialOutcome.Succeeded;
            StepResult result;
            var takes = TimeSpan.Zero;
            switch (step)
            {
                case Step.Command s:
                    var command = effects.OfType<TrialEffect.Command>().FirstOrDefault();
                    var (does, refused) = (command?.Devices.Count ?? 0, command?.Refused.Count ?? 0);
                    takes = outcome == TrialOutcome.TimedOut && does > 0 ? s.Timeout : TimeSpan.Zero;
                    result = command is null ? new StepResult(0, 0, AutomationErrors.StepTargetInvalid) : does + refused == 0 ? new StepResult(0, 0, AutomationErrors.TargetEmpty)
                        : outcome == TrialOutcome.Succeeded ? new StepResult(does, refused, refused > 0 ? AutomationErrors.StepCommandFailed : null)
                        : new StepResult(0, does + refused, takes > TimeSpan.Zero ? AutomationErrors.StepTimedOut : AutomationErrors.StepCommandFailed);
                    break;
                case Step.StartAutomation s:
                    takes = outcome == TrialOutcome.TimedOut ? s.Timeout : TimeSpan.Zero;
                    result = new StepResult(0, 0, outcome switch
                    {
                        TrialOutcome.Succeeded => null,
                        TrialOutcome.TimedOut => AutomationErrors.StepTimedOut,
                        _ => s.Waits ? AutomationErrors.CallFailed : AutomationErrors.StartCannotRun,
                    }, Run: AutomationRunId.New());
                    break;
                case Step.OnCameras:
                    result = Filmed(step.Id, effects.OfType<TrialEffect.Films>().FirstOrDefault(), outcome == TrialOutcome.Succeeded);
                    break;
                default:
                    var raised = effects.OfType<TrialEffect.Other>().Select(e => e.Request).OfType<EffectRequest.Raise>().FirstOrDefault()?.Alarm.Id;
                    result = outcome == TrialOutcome.Succeeded ? new StepResult(0, 0, null, raised)
                        : new StepResult(0, 0, step is Step.Notify ? AutomationErrors.StepNobodyNotified : AutomationErrors.StepEffectUnknown);
                    break;
            }

            return (_now + takes, strand, step, result);
        }

        /// <summary>What a step with cameras gives; whom it reaches are those who are signed in at the moment of the test.</summary>
        private StepResult Filmed(string step, TrialEffect.Films? films, bool works)
        {
            if (films is null)
            {
                return new StepResult(0, 0, AutomationErrors.StepTargetInvalid);
            }

            var (does, refused) = (films.Cameras.Allowed.Count, films.Cameras.Refused.Count);
            if (films.Request is EffectRequest.Show show)
            {
                var error = !works ? AutomationErrors.StepEffectUnknown
                    : !_owner._cameras.MayShow(_compiled.Automation.Identity) || (does == 0 && refused > 0) ? AutomationErrors.IdentityMissingRights
                    : does == 0 && show.Text.Length == 0 ? AutomationErrors.StepNoCamera : null;
                return new StepResult(0, 0, error) { Values = Values(("reached", error is null ? _reached.GetValueOrDefault(step) : 0)) };
            }

            return does + refused == 0 ? new StepResult(0, 0, AutomationErrors.StepNoCamera)
                : new StepResult(0, 0, !works ? AutomationErrors.StepEffectUnknown : refused > 0 ? AutomationErrors.IdentityMissingRights : null)
                {
                    Values = Values((films.Request is EffectRequest.Photograph ? "taken" : "marked", works ? does : 0), ("failed", works ? refused : does + refused)),
                };

            static Dictionary<string, WpValue> Values(params (string Name, int Count)[] counts) => counts.ToDictionary(c => c.Name, c => WpValue.Int(c.Count), StringComparer.Ordinal);
        }

        /// <summary>The devices a command would go to, as the command service finds them for the identity (spec CMD §10).</summary>
        private TrialEffect.Command Command(CommandRequest request)
        {
            var identity = _compiled.Automation.Identity;
            var permission = PermissionCode.FromTrusted("commands." + request.Path.Value);
            bool May(PermissionCode what, Device d) => _owner._rights.Authorize(identity, what, new AuthorizationTarget.Device(d.Id), _now).Allowed;
            IReadOnlyList<DeviceId> named = request.Target switch { CommandTargetSpec.Device one => [one.Id], CommandTargetSpec.Devices some => some.Ids, _ => [] };
            List<Device> found = [.. (request.Target is CommandTargetSpec.Selector several ? _owner._site.Devices(several.Query) : named.Select(_owner._site.Find).OfType<Device>()).Where(d => May(_view, d))];

            // One that is not there and one the identity may not see look the same.
            var hidden = named.Where(id => !found.Exists(d => d.Id == id)).Select(id => (id, (string?)null));
            var takes = found.ToLookup(d => May(permission, d) && _owner._site.Of(d)?.Commands.ContainsKey(request.Path) == true);
            return new TrialEffect.Command(request, [.. takes[true]], [.. takes[false].Select(d => (d.Id, (string?)DeviceObject.NameOf(d))), .. hidden]);
        }
    }

    /// <summary>The trigger, which tells what the flow asks for and nobody gave.</summary>
    private sealed class Asked(IExprObject trigger, Action<string> missing) : IExprObject
    {
        public bool TryGetMember(string name, out WpValue value)
        {
            var found = trigger.TryGetMember(name, out value);
            if (!found)
            {
                missing(name);
            }

            return found;
        }

        public bool HasMember(string name)
        {
            var has = trigger.HasMember(name);
            if (!has)
            {
                missing(name);
            }

            return has;
        }

        public bool TryCallMethod(string name, IReadOnlyList<WpValue> arguments, out WpValue result) => trigger.TryCallMethod(name, arguments, out result);
    }
}
